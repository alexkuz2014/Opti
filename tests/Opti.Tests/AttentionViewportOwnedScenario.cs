using Opti.Core.Fixes;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.ViewModels;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

/// <summary>Owned test-only emulation of the reported HAGS drift and unreadable rows.
/// Production startup/services are never constructed; no native provider or system writes.</summary>
public sealed class AttentionViewportOwnedScenario : IAsyncDisposable
{
    private readonly string _directory;
    private readonly ViewModelTests.FakeServices _host;
    private readonly PassiveProvider _provider;
    private readonly string _hagsTarget;
    private readonly long[] _recordIds;
    public MainViewModel Main { get; }

    private sealed class PassiveProvider : IMonitoringService
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public async Task<MonitoringResult> RunAsync(MonitoringDuration duration,
            IProgress<MonitoringProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Assert.Equal(MonitoringDuration.Minutes5, duration);
            Assert.Equal(1, Interlocked.Increment(ref Calls));
            Started.TrySetResult();
            try
            {
                // In-flight passive observation only; no invented completed measurements.
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("Synthetic passive window unexpectedly finished.");
            }
            finally { Ended.TrySetResult(); }
        }
    }

    private AttentionViewportOwnedScenario(string directory, MainViewModel main, ViewModelTests.FakeServices host,
        PassiveProvider provider, string target)
    {
        _directory = directory;
        Main = main;
        _host = host;
        _provider = provider;
        _hagsTarget = target;
        _recordIds = host.Journal.GetAll().Select(r => r.Id).Order().ToArray();
    }

    public static async Task<AttentionViewportOwnedScenario> CreateAsync()
    {
        var directory = Directory.CreateTempSubdirectory("opti-attention-viewport-owned-").FullName;
        MainViewModel? main = null;
        var provider = new PassiveProvider();
        try
        {
            var host = new ViewModelTests.FakeServices(directory, "desktop-rtx", _ => 16)
            {
                SystemMonitoring = provider,
                Confirm = (_, _) => throw new InvalidOperationException("Visual fixture must not consent or apply."),
                AppVersion = "fixture"
            };
            host.Settings.CheckForUpdates = false;
            host.Settings.StartupPassiveObservation = true;
            var target = Targets.Reg(HagsAbFix.Key, "HwSchMode");
            host.Journal.Append(new ChangeRecord
            {
                SessionId = "fixture-attention", FixId = FixIds.HagsAb, Type = ChangeType.Registry,
                Target = target, Before = StateValue.DWord(1), After = StateValue.DWord(2)
            });
            host.Map[ChangeType.Registry].Seed(target, StateValue.DWord(1));
            for (int i = 0; i < 9; i++)
                host.Journal.Append(new ChangeRecord
                {
                    SessionId = "fixture-attention", FixId = FixIds.PowerSchemePerf, Type = ChangeType.PowerSetting,
                    Target = "fixture-unreadable-power-" + i, Before = StateValue.Str("original"), After = StateValue.Str("applied")
                });
            main = new MainViewModel(host);
            main.Home.CheckDrift();
            main.QuickMonitor.StartStartupObservation();
            await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
            var result = new AttentionViewportOwnedScenario(directory, main, host, provider, target);
            result.Verify(active: true);
            return result;
        }
        catch
        {
            main?.QuickMonitor.Shutdown(); main?.Game.Shutdown();
            if (provider.Calls > 0) await provider.Ended.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Directory.Delete(directory, recursive: true);
            throw;
        }
    }

    public async Task WaitPausedAsync()
    {
        await _provider.Ended.Task.WaitAsync(TimeSpan.FromSeconds(4));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (Main.QuickMonitor.IsStartupObservationRunning) await Task.Delay(10, limit.Token);
        Verify(active: false);
    }

    public void Verify(bool active)
    {
        Assert.Same(Main.Home, Main.CurrentPage);
        Assert.Null(Main.Session);
        Assert.False(Main.QuickMonitor.HasResult);
        Assert.False(Main.QuickMonitor.IsRunning);
        Assert.True(Main.Home.HasDriftChanges);
        Assert.Contains("HAGS", Main.Home.DriftText);
        Assert.Contains("Подтверждённых отклонений: 1", Main.Home.DriftText);
        Assert.Contains("Не удалось проверить настроек: 9", Main.Home.DriftText);
        Assert.True(Main.QuickMonitor.StartupObservationControlsAvailable);
        Assert.Equal(active, Main.QuickMonitor.StartupObservationEnabled);
        Assert.Equal(active, Main.QuickMonitor.IsStartupObservationRunning);
        Assert.Equal(active ? "Фон: системные счётчики (без кадров и изменений)." : "Фон: пауза.",
            Main.QuickMonitor.StartupObservationStatus);
        Assert.Equal(active, Main.QuickMonitor.PauseStartupObservationCommand.CanExecute(null));
        Assert.Equal(!active, Main.QuickMonitor.ResumeStartupObservationCommand.CanExecute(null));
        Assert.Equal(1, _provider.Calls);
        var primary = Assert.IsType<HomeViewModel.PrimaryActionCard>(Main.Home.PrimaryAction);
        Assert.Equal("Ускорить", primary.Title);
        Assert.True(Main.Home.ExecutePrimaryCommand.CanExecute(primary));
        Assert.Contains("без изменений", primary.Hint);
        Assert.Contains("после проверки истории", primary.Hint);
        Assert.False(Main.Home.OptimizeCommand.CanExecute(null));
        Assert.False(Main.Home.MaximumCommand.CanExecute(null));
        Assert.False(Main.QuickMonitor.ReviewPlanCommand.CanExecute(null));
        Assert.All(_host.Journal.GetAll(), row => Assert.False(row.RolledBack));
        Assert.Equal(_recordIds, _host.Journal.GetAll().Select(r => r.Id).Order().ToArray());
        var hags = Assert.Single(_host.Journal.GetAll(), r => r.FixId == FixIds.HagsAb);
        Assert.Equal(StateValue.DWord(2), hags.After);
        Assert.Equal(StateValue.DWord(1), _host.Map[ChangeType.Registry].Read(_hagsTarget));
        Assert.All(_host.Map.Values, backend => Assert.Empty(backend.Writes));
        Assert.Empty(_host.Opened);
        Assert.False(_host.Restarted);
        Assert.Equal(0, _host.KeepAwakeCalls);
    }

    public async ValueTask DisposeAsync()
    {
        Main.QuickMonitor.Shutdown();
        Main.Game.Shutdown();
        await _provider.Ended.Task.WaitAsync(TimeSpan.FromSeconds(4));
        Directory.Delete(_directory, recursive: true);
    }
}

public sealed class AttentionViewportOwnedScenarioTests
{
    [Fact]
    public async Task RealOwnedAttentionAndBackgroundPauseRemainReadOnly()
    {
        await using var scenario = await AttentionViewportOwnedScenario.CreateAsync();
        scenario.Main.QuickMonitor.PauseStartupObservationCommand.Execute(null);
        await scenario.WaitPausedAsync();
    }
}
