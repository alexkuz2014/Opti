using Opti.Native;
using Opti.ViewModels;
using Opti.Workflow.Game;

namespace Opti.Tests;

public sealed class ResourceFocusHostTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-focus-page-");
    public void Dispose() => _dir.Delete(recursive: true);

    [Fact]
    public async Task ConsentThenTimerRestoresOnlyTheSelectedProcessWithoutASecondWrite()
    {
        var fixture = Setup();
        var page = fixture.Main.Resources;
        ResourceNavigationTests.Open(fixture.Main);
        page.ObserveBackgroundFocus();
        Assert.Equal(0, fixture.Reads);
        page.ReviewFocusCommand.Execute(null);
        Assert.Null(page.SelectedFocusChoice);
        Assert.False(page.StartFocusCommand.CanExecute(null));
        Assert.Equal(1, fixture.Reads);
        Assert.Empty(fixture.Target.Writes);

        page.SelectedFocusChoice = Assert.Single(page.FocusChoices);
        await page.StartFocusCommand.ExecuteAsync(null);
        Assert.Single(fixture.Target.Writes);
        Assert.Single(fixture.Prompts);
        Assert.Contains("10 минут", fixture.Prompts[0]);
        Assert.Contains("аварийном", fixture.Prompts[0]);
        Assert.True(page.CanStopFocus);
        Assert.Contains("подтвердила EcoQoS", page.FocusObservation);

        page.BackToTweaksCommand.Execute(null);
        fixture.Clock.Elapse(TimeSpan.FromMinutes(10));
        page.ObserveBackgroundFocus();
        Assert.Equal([BackgroundEfficiency.EcoQoS, BackgroundEfficiency.SystemManaged], fixture.Target.Writes);
        Assert.False(page.CanStopFocus);
        Assert.Contains("Возврат системного режима подтверждён", page.FocusObservation);
        page.ShutdownBackgroundFocus();
        Assert.Equal(2, fixture.Target.Writes.Count);
    }

    [Fact]
    public async Task BackAndReopenPreserveTheActiveLeaseAndExplicitStopRoute()
    {
        var fixture = Setup();
        var page = fixture.Main.Resources;
        ResourceNavigationTests.Open(fixture.Main);
        page.ReviewFocusCommand.Execute(null);
        page.SelectedFocusChoice = Assert.Single(page.FocusChoices);
        await page.StartFocusCommand.ExecuteAsync(null);
        Assert.True(page.CanStopFocus);
        page.BackToTweaksCommand.Execute(null);
        Assert.Same(fixture.Main.Tweaks, fixture.Main.CurrentPage);
        Assert.Single(fixture.Target.Writes);
        Assert.Empty(page.FocusChoices);
        ResourceNavigationTests.Open(fixture.Main);
        Assert.Same(page, fixture.Main.CurrentPage);
        Assert.True(page.CanStopFocus);
        Assert.True(page.StopFocusCommand.CanExecute(null));
        page.StopFocusCommand.Execute(null);
        Assert.Equal([BackgroundEfficiency.EcoQoS, BackgroundEfficiency.SystemManaged], fixture.Target.Writes);
        page.ShutdownBackgroundFocus();
        Assert.Equal(2, fixture.Target.Writes.Count);
    }

    [Fact]
    public async Task RefusalAndLeavingThePageDuringConfirmationNeverStartTheMode()
    {
        var fixture = Setup();
        var page = fixture.Main.Resources;
        ResourceNavigationTests.Open(fixture.Main);
        page.ReviewFocusCommand.Execute(null);
        page.SelectedFocusChoice = Assert.Single(page.FocusChoices);
        fixture.Services.ConfirmAnswer = false;
        await page.StartFocusCommand.ExecuteAsync(null);
        Assert.Empty(fixture.Target.Writes);

        Assert.Empty(page.FocusChoices);
        Assert.Null(page.SelectedFocusChoice);
        page.ReviewFocusCommand.Execute(null);
        page.SelectedFocusChoice = Assert.Single(page.FocusChoices);

        fixture.Services.Confirm = (_, _) =>
        {
            page.BackToTweaksCommand.Execute(null);
            return Task.FromResult(true);
        };
        await page.StartFocusCommand.ExecuteAsync(null);
        Assert.Empty(fixture.Target.Writes);
        Assert.False(page.CanStopFocus);
        Assert.Empty(page.FocusChoices);
    }

    [Fact]
    public async Task NormalCloseRestoresAnActiveModeButNeverOverwritesAnExternalChange()
    {
        foreach (bool external in new[] { false, true })
        {
            var fixture = Setup();
            var page = fixture.Main.Resources;
            ResourceNavigationTests.Open(fixture.Main);
            page.ReviewFocusCommand.Execute(null);
            page.SelectedFocusChoice = Assert.Single(page.FocusChoices);
            await page.StartFocusCommand.ExecuteAsync(null);
            Assert.True(page.CanStopFocus);
            if (external) fixture.Target.Policy = BackgroundEfficiency.Other;

            page.ShutdownBackgroundFocus();
            Assert.Equal(external ? 1 : 2, fixture.Target.Writes.Count);
            Assert.False(page.CanStopFocus);
            Assert.Contains(external ? "Opti её не менял" : "Возврат системного режима подтверждён", page.FocusObservation);
        }
    }

    private Fixture Setup()
    {
        var services = new ViewModelTests.FakeServices(_dir.FullName, "fresh-install",
            _ => throw new InvalidOperationException("No benchmark"));
        var result = new Fixture(services);
        services.Processes = result;
        services.Confirm = (_, message) =>
        {
            result.Prompts.Add(message);
            return Task.FromResult(services.ConfirmAnswer);
        };
        return result;
    }

    private sealed class Fixture : IProcessControl
    {
        private readonly BackgroundFocus _focus;
        public List<string> Prompts { get; } = [];
        public int Reads { get; private set; }
        public MainViewModel Main { get; }
        public ViewModelTests.FakeServices Services { get; }
        public Target Target { get; } = new();
        public Clock Clock { get; } = new();

        public Fixture(ViewModelTests.FakeServices services)
        {
            Services = services;
            _focus = new(() => { Reads++; return [Target.Identity]; }, expected =>
                expected == Target.Identity ? Target : null, Clock);
            Main = new MainViewModel(services);
        }

        public IReadOnlyList<ProcInfo> List() => [];
        public BackgroundFocus? CreateBackgroundFocus(TimeProvider? clock = null) => _focus;
    }

    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Elapse(TimeSpan elapsed) => _ticks += elapsed.Ticks;
    }

    private sealed class Target : IBackgroundFocusTarget
    {
        public BackgroundFocusProcess Identity { get; } = new(BackgroundFocusApp.Paint, int.MaxValue, 1, 1, 1);
        public BackgroundEfficiency Policy { get; set; } = BackgroundEfficiency.SystemManaged;
        public List<BackgroundEfficiency> Writes { get; } = [];
        public BackgroundFocusRead Read() => new(Policy, true);
        public BackgroundFocusWrite EnableFromSystemManaged() => Write(BackgroundEfficiency.EcoQoS);
        public BackgroundFocusWrite RestoreSystemManaged() => Write(BackgroundEfficiency.SystemManaged);
        private BackgroundFocusWrite Write(BackgroundEfficiency value)
        {
            Policy = value;
            Writes.Add(value);
            return BackgroundFocusWrite.Accepted;
        }
        public void Dispose() { }
    }
}
