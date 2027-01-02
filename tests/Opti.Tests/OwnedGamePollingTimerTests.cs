using Opti.Native;
using Opti.ViewModels;
using Opti.Workflow.Game;

namespace Opti.Tests;

public sealed class OwnedGamePollingTimerTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-owned-game-timer-");
    private readonly GameCpuFixture _apps = new();
    private readonly ViewModelTests.FakeServices _services;
    private readonly MainViewModel _main;
    private GameViewModel Page => _main.Game;

    public OwnedGamePollingTimerTests()
    {
        _services = new ViewModelTests.FakeServices(_dir.FullName, "desktop-rtx", _ => 8) { Processes = _apps };
        _main = new MainViewModel(_services);
    }

    public void Dispose() => _dir.Delete(recursive: true);

    private sealed class Timer(GameViewModel owner)
    {
        public bool Enabled;
        public bool IgnoreSet;
        public bool ThrowRead;
        public List<bool> Changes { get; } = [];
        public int Callbacks;
        public void Set(bool state)
        {
            Changes.Add(state);
            if (!IgnoreSet) Enabled = state;
        }
        public bool Read() => ThrowRead ? throw new IOException("unsafe diagnostic detail") : Enabled;
        public void AdvanceSlots(int slots)
        {
            for (int i = 0; i < slots; i++)
                if (Enabled) { Callbacks++; owner.Tick(); }
        }
    }

    [Fact]
    public void DisabledPolicyStopsActualOwnedTimerAndRemovesNoOpCallbacks()
    {
        Assert.False(_services.Settings.ThrottleBackground);
        var baseline = new Timer(Page) { Enabled = true };
        baseline.AdvanceSlots(12); // Former unconditional 5-second timer, one idealized minute.
        Assert.Equal(12, baseline.Callbacks);
        Assert.Equal(0, _apps.Samples);
        Assert.Empty(_apps.Writes);
        var owned = new Timer(Page) { Enabled = true };
        using var schedule = new OwnedGamePollingTimer(Page, owned.Set, owned.Read);
        Assert.Equal([false], owned.Changes);
        Assert.False(owned.Enabled);
        Assert.Contains("остановлен", Page.OwnPollingStatus);
        owned.AdvanceSlots(12);
        Assert.Equal(0, owned.Callbacks);
        Assert.Equal(0, _apps.Samples);
        Assert.Empty(_apps.Writes);
        Assert.False(_services.Settings.ThrottleBackground);
    }

    [Fact]
    public void ActualGameToggleStartsOwnedTimerAndRetainsExistingRollbackAndManualRecheck()
    {
        var timer = new Timer(Page);
        using var schedule = new OwnedGamePollingTimer(Page, timer.Set, timer.Read);
        _main.Navigate(_main.Home);
        Page.ThrottleBackground = true; // stale hidden page is not consent
        Assert.False(timer.Enabled);
        Assert.Empty(timer.Changes);
        _main.Navigate(Page);
        Page.ThrottleBackground = true; // actual bound user opt-in
        Assert.True(timer.Enabled);
        Assert.Equal([true], timer.Changes);
        Assert.Contains("включён", Page.OwnPollingStatus);
        Assert.Empty(_apps.Writes);
        timer.AdvanceSlots(2);
        Assert.Empty(_apps.Writes);
        timer.AdvanceSlots(1);
        Assert.Single(_apps.Writes); // prior existing constrained fake EcoQoS route only

        _apps.FailRead = true;
        Page.ThrottleBackground = false;
        Assert.False(timer.Enabled);
        Assert.Equal([true,false], timer.Changes);
        Assert.Contains("остановлен", Page.OwnPollingStatus);
        Assert.Contains("Не удалось подтвердить возврат", Page.ThrottleStatus);
        Assert.Equal("Перепроверить и вернуть", Page.VerifyReturnText);
        var samples = _apps.Samples;
        timer.AdvanceSlots(12);
        Assert.Equal(samples, _apps.Samples);
        Assert.Single(_apps.Writes);
        _apps.FailRead = false;
        Page.VerifyReturnCommand.Execute(null); // retain existing explicit rollback route
        Assert.Equal([BackgroundEfficiency.EcoQoS, BackgroundEfficiency.SystemManaged], _apps.Writes);
        Assert.Null(Page.VerifyReturnText);
        Page.Shutdown();
        Assert.Equal(2, _apps.Writes.Count);
        Assert.Equal([true,false], timer.Changes);
    }

    [Fact]
    public void PreviouslyConsentedSettingStartsAtStartupAndShutdownStopsWithoutChangingConsent()
    {
        _services.Settings.ThrottleBackground = true;
        var timer = new Timer(Page);
        using var schedule = new OwnedGamePollingTimer(Page, timer.Set, timer.Read);
        Assert.True(timer.Enabled);
        Assert.Equal([true], timer.Changes);
        Assert.Equal(0, _apps.Samples); // initial timer start is not an immediate sample
        Page.Shutdown();
        Assert.False(timer.Enabled);
        Assert.True(_services.Settings.ThrottleBackground); // no new settings write/normalization
        Assert.Equal([true,false], timer.Changes);
        Assert.Contains("остановлен", Page.OwnPollingStatus);
        timer.AdvanceSlots(12);
        Assert.Equal(0, timer.Callbacks);
        Assert.Empty(_apps.Writes);
    }

    [Fact]
    public void ReadbackMismatchHasNoSuccessfulReceiptOrRetryAndDisposeDetaches()
    {
        var timer = new Timer(Page) { Enabled = true, IgnoreSet = true };
        var schedule = new OwnedGamePollingTimer(Page, timer.Set, timer.Read);
        Assert.Equal([false], timer.Changes);
        Assert.True(timer.Enabled);
        Assert.Contains("не подтверждено", Page.OwnPollingStatus);
        timer.AdvanceSlots(12); // defensive Tick guard remains if scheduler fails
        Assert.Equal(0, _apps.Samples);
        Assert.Empty(_apps.Writes);
        timer.ThrowRead = true;
        schedule.Dispose();
        Assert.Contains("не подтверждено", Page.OwnPollingStatus);
        Assert.DoesNotContain("unsafe", Page.OwnPollingStatus);
        _main.Navigate(Page);
        Page.ThrottleBackground = true;
        Assert.Equal([false], timer.Changes); // detached; no callback to disposed owner
        Page.Shutdown();
    }

    [Fact]
    public void AppAndGamePageWireActualDispatcherStateAndReceipt()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Opti.sln"))) root = root.Parent;
        Assert.NotNull(root);
        var app = File.ReadAllText(Path.Combine(root!.FullName, "src/Opti.App/App.xaml.cs"));
        Assert.Contains("new OwnedGamePollingTimer(vm.Game,", app);
        Assert.Contains("enabled => gameTimer.IsEnabled = enabled, () => gameTimer.IsEnabled", app);
        Assert.DoesNotContain("gameTimer.Start();", app);
        Assert.Contains("_gamePolling?.Dispose();", app);
        Assert.Contains("vm.Game.Tick()", app);
        var view = File.ReadAllText(Path.Combine(root.FullName, "src/Opti.App/Views/GameView.xaml"));
        Assert.Contains("Text=\"{Binding OwnPollingStatus}\"", view);
    }
}
