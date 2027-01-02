using Opti.Core.Stutter;
using Opti.Native;
using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Game;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class GameRestoreStatusTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-restore-status-");
    private readonly GameCpuFixture _apps = new();
    private readonly MainViewModel _main;
    private readonly ViewModelTests.FakeServices _services;
    private GameViewModel Page => _main.Game;

    public GameRestoreStatusTests()
    {
        _services = new ViewModelTests.FakeServices(_dir.FullName, "desktop-rtx", _ => 8) { Processes = _apps };
        _main = new MainViewModel(_services);
        _main.Navigate(Page);
    }

    public void Dispose() => _dir.Delete(recursive: true);

    private void Start()
    {
        Page.ThrottleBackground = true;
        Page.Tick();
        Page.Tick();
        Assert.Empty(_apps.Writes);
        Page.Tick();
        Assert.Single(_apps.Writes);
        Assert.Contains("подтвердила EcoQoS", Page.ThrottleStatus);
        Assert.Contains("Paint", Page.ThrottleStatus);
        Assert.Contains("95 %", Page.ThrottleStatus);
        Assert.Contains("20 %", Page.ThrottleStatus);
        Assert.Contains("FPS не измерялось", Page.ThrottleStatus);
    }

    private sealed class BlockingMonitor : IMonitoringService
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<MonitoringResult> RunAsync(MonitoringDuration duration, IProgress<MonitoringProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            var end = DateTimeOffset.UtcNow;
            return new(duration, end, end, TimeSpan.Zero, TimeSpan.FromSeconds(5), (int)duration * 12,
                0, 0, true, []);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualHomeMonitoringReturnsExistingGameLeaseAtNextTickWithoutRestartingIt(bool primaryButton)
    {
        Start();
        var monitor = new BlockingMonitor();
        _services.SystemMonitoring = monitor;
        _main.Navigate(_main.Home);
        Task work;
        if (primaryButton)
        {
            var card = Assert.IsType<HomeViewModel.PrimaryActionCard>(_main.Home.PrimaryAction);
            Assert.Equal("Ускорить", card.Title);
            Assert.True(_main.Home.ExecutePrimaryCommand.CanExecute(card));
            work = _main.Home.ExecutePrimaryCommand.ExecuteAsync(card);
        }
        else
        {
            Assert.True(_main.QuickMonitor.StartQuickCommand.CanExecute(null));
            work = _main.QuickMonitor.StartQuickCommand.ExecuteAsync(null);
        }
        try
        {
            await monitor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(_main.QuickMonitor.IsRunning);
            int probes = 0;
            _apps.Modify = sample => { probes++; return sample; };
            Page.Tick();
            Assert.Contains("Для другой операции Opti", Page.ThrottleStatus);
            Assert.Equal([BackgroundEfficiency.EcoQoS, BackgroundEfficiency.SystemManaged], _apps.Writes);
            Assert.True(Page.ThrottleBackground);
            Assert.True(_services.Settings.ThrottleBackground);
            for (int i = 0; i < 3; i++) Page.Tick();
            Assert.Equal(0, probes);
        }
        finally
        {
            _main.QuickMonitor.StopCommand.Execute(null);
            await work.WaitAsync(TimeSpan.FromSeconds(5));
        }
        for (int i = 0; i < 8; i++) Page.Tick();
        Page.Shutdown();
        Assert.Equal(1, _apps.Opens);
        Assert.Equal(2, _apps.Writes.Count);
        Assert.Empty(_services.Journal.GetAll());
        Assert.All(_services.Map.Values, backend => Assert.Empty(backend.Writes));
    }

    [Fact]
    public void StaleGamePageCannotGrantConsentAndHiddenReturnCommandCannotInterruptALiveLease()
    {
        _main.Navigate(_main.Home);
        Page.ThrottleBackground = true;
        Assert.False(Page.ThrottleBackground);
        Assert.False(_services.Settings.ThrottleBackground);
        Assert.Equal(0, _apps.Samples);
        _main.Navigate(Page);
        Start();
        Page.VerifyReturnCommand.Execute(null);
        Assert.Single(_apps.Writes);
        Page.Shutdown();
        Assert.Equal(2, _apps.Writes.Count);
    }

    [Theory]
    [InlineData("ThrottleBackground")]
    [InlineData("throttleBackground")]
    public void OlderSavedSwitchDoesNotAuthorizeChangingANewApp(string oldKey)
    {
        string path = Path.Combine(_dir.FullName, "settings.json");
        File.WriteAllText(path, "{\"" + oldKey + "\":true}");
        _services.Settings.ThrottleBackground = OptiSettings.Load(path).ThrottleBackground;
        Page.OnShown();
        for (int i = 0; i < 10; i++) Page.Tick();
        Assert.False(Page.ThrottleBackground);
        Assert.Equal(0, _apps.Samples);
        Assert.Empty(_apps.Writes);

        Start();
        Assert.True(OptiSettings.Load(path).ThrottleBackground);
        Assert.DoesNotContain("ThrottleBackground", File.ReadAllText(path), StringComparison.OrdinalIgnoreCase);
        Page.ThrottleBackground = false;
        Assert.False(OptiSettings.Load(path).ThrottleBackground);
        Assert.Contains("подтвердила возврат", Page.ThrottleStatus);
        Assert.Equal([BackgroundEfficiency.EcoQoS, BackgroundEfficiency.SystemManaged], _apps.Writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnknownStateRemainsVisibleUntilExplicitRecheck(bool disable)
    {
        Start();
        _apps.FailRead = true;
        if (disable) Page.ThrottleBackground = false;
        else { _apps.Foreground = false; Page.Tick(); }

        var warning = Assert.IsType<string>(Page.ThrottleStatus);
        Assert.Contains("Не удалось подтвердить возврат", warning);
        Assert.Contains("Диспетчере задач", warning);
        Assert.DoesNotContain(_apps.Identity.ProcessId.ToString(), warning);
        Assert.DoesNotContain(_apps.Game.Name, warning);
        Assert.DoesNotContain(_dir.FullName, warning);
        Assert.Equal("Перепроверить и вернуть", Page.VerifyReturnText);
        _apps.FailRead = false;
        int reads = _apps.Samples;
        Page.Tick();
        Assert.Equal(reads, _apps.Samples);
        Assert.Equal(warning, Page.ThrottleStatus);
        Assert.Single(_apps.Writes);
        Page.VerifyReturnCommand.Execute(null);
        Assert.Equal([BackgroundEfficiency.EcoQoS, BackgroundEfficiency.SystemManaged], _apps.Writes);
        Assert.Contains("подтвердила возврат", Page.ThrottleStatus);
        Assert.Null(Page.VerifyReturnText);
        Page.Shutdown();
        Assert.Equal(2, _apps.Writes.Count);
    }

    [Fact]
    public void AcknowledgedButUnobservedRestoreStaysCheckOnlyEvenAcrossShutdown()
    {
        Start();
        _apps.IgnoreRestore = true;
        Page.ThrottleBackground = false;
        Assert.Contains("Не удалось подтвердить возврат", Page.ThrottleStatus);
        Assert.Equal("Проверить возврат", Page.VerifyReturnText);
        for (int i = 0; i < 5; i++)
        {
            Page.Tick();
            Page.VerifyReturnCommand.Execute(null);
        }
        Page.Shutdown();
        Page.Shutdown();
        Assert.Equal(2, _apps.Writes.Count);
    }

    [Fact]
    public async Task GameAndManualResourceLeaseShareCustody()
    {
        Start();
        var resources = _main.Resources;
        ResourceNavigationTests.Open(_main);
        resources.ReviewFocusCommand.Execute(null);
        Assert.Empty(resources.FocusChoices);
        Assert.False(resources.StartFocusCommand.CanExecute(null));
        Assert.Single(_apps.Writes);
        _apps.Foreground = false;
        Page.Tick();
        resources.ReviewFocusCommand.Execute(null);
        resources.SelectedFocusChoice = Assert.Single(resources.FocusChoices);
        _services.ConfirmAnswer = true;
        await resources.StartFocusCommand.ExecuteAsync(null);
        Assert.True(resources.CanStopFocus);
        _apps.Foreground = true;
        _apps.Game = _apps.Game with { CreatedFileTime = 99 };
        for (int i = 0; i < 4; i++) Page.Tick();
        Assert.Contains("другой операцией", Page.ThrottleStatus);
        Page.Shutdown();
        Assert.Equal(3, _apps.Writes.Count);
        resources.ShutdownBackgroundFocus();
        Assert.Equal(4, _apps.Writes.Count);
    }

    private sealed class Sampler : IStutterSampler
    {
        public StutterSample Sample() => new(96, 1, 1, 2, 0, 3, 8000, "Other", 4, null, null);
    }

    [Fact]
    public async Task StutterShowsPerInstancePressureAndNavigatesWithoutStartingAnyMutation()
    {
        _services.StutterSampler = new Sampler();
        _apps.Game = _apps.Game with { Name = "My.Title" };
        _main.Session = new TuneSession { GameProcess = @"D:\Custom\My.Title.exe" };
        _main.Navigate(_main.Stutter);
        _main.Stutter.Seconds = 4;
        var check = _main.Stutter.StartCommand.ExecuteAsync(null);
        Assert.True(_main.Stutter.IsRunning);
        // Even a previously enabled Game policy must not initiate changes during the read-only run.
        _services.Settings.ThrottleBackground = true;
        for (int i = 0; i < 5; i++) Page.Tick();
        _services.Settings.ThrottleBackground = false;
        await check;
        Assert.True(_main.Stutter.HasGamePressure);
        Assert.Contains("My.Title", _main.Stutter.Summary);
        Assert.Contains("Paint", _main.Stutter.Summary);
        Assert.Contains("не доказательство", _main.Stutter.Summary);
        Assert.DoesNotContain(_apps.Identity.ProcessId.ToString(), _main.Stutter.Summary);
        _main.Stutter.OpenGamePolicyCommand.Execute(null);
        Assert.Same(Page, _main.CurrentPage);
        Assert.False(Page.ThrottleBackground);
        Assert.Empty(_apps.Writes);
        Assert.Equal(0, _apps.Reviews);
        Start(); // fresh samples required even after Stutter supplied evidence
        Page.Shutdown();
        _main.Session = new TuneSession();
        Assert.False(_main.Stutter.HasGamePressure);
    }

    [Fact]
    public async Task CancellationDiscardsEvidenceAndOptionalProbeFailureKeepsOtherCounters()
    {
        using var cts = new CancellationTokenSource();
        _apps.Modify = s => { if (_apps.Samples == 4) cts.Cancel(); return s; };
        var canceled = await StutterCheck.RunAsync(new Sampler(), null, 8, n => n == "cs2", 16000, null,
            cts.Token, tick: TimeSpan.Zero, gameProcesses: _apps);
        Assert.Null(canceled.GameCpu);
        _apps.FailProbe = true;
        var fallback = await StutterCheck.RunAsync(new Sampler(), null, 8, n => n == "cs2", 16000, null,
            CancellationToken.None, tick: TimeSpan.Zero, gameProcesses: _apps);
        Assert.Null(fallback.GameCpu);
        Assert.Equal(8, fallback.Info.Seconds);
        Assert.Empty(_apps.Writes);
    }
}
