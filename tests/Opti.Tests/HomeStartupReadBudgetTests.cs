using Opti.Core.Fixes;
using Opti.Fixes.Backends;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class HomeStartupReadBudgetTests
{
    private sealed class CountingRegistry : IStateBackend
    {
        public ChangeType Type => ChangeType.Registry;
        public List<string> Reads { get; } = new();
        public StateValue Read(string target)
        {
            Reads.Add(target);
            return StateValue.DWord(0);
        }
        public void Write(string target, StateValue value) => throw new InvalidOperationException("Startup verification is read-only.");
    }

    [Fact]
    public async Task ResumingUnchangedAppliedSessionChecksEachTrackedSettingOnce()
    {
        using var scratch = new ScratchFolder();
        var counter = new CountingRegistry();
        var services = new ViewModelTests.FakeServices(scratch.Path, "desktop-rtx", _ => 8,
            new BackendRegistry([counter]));
        var saved = new TuneSession { Profile = services.Profile, Stage = SessionStage.Applied, SkipMeasure = true };
        services.Workflow.Store.Save(saved);
        var target = Targets.Reg(@"HKCU\Software\OptiFake", "Preference");
        services.Journal.Append(new ChangeRecord
        {
            SessionId = saved.Id, FixId = FixIds.GameModeOn, Type = ChangeType.Registry,
            Target = target, Before = StateValue.DWord(0), After = StateValue.DWord(1),
        });
        var main = new MainViewModel(services);

        await main.InitializeAsync();

        Assert.Equal(saved.Id, main.Session?.Id);
        Assert.Equal(SessionStage.Applied, main.Session?.Stage);
        Assert.Same(main.Home, main.CurrentPage);
        Assert.True(main.Home.HasDriftChanges);
        Assert.Equal(target, Assert.Single(counter.Reads));
        Assert.Single(services.Journal.GetAll());
    }

    private sealed class ScratchFolder : IDisposable
    {
        private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-read-budget-");
        public string Path => _dir.FullName;
        public void Dispose() => _dir.Delete(true);
    }
}
