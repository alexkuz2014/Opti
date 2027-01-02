using System.Threading.Channels;
using System.Xml.Linq;
using Opti.ViewModels;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class FlightRecorderHomePrimaryRouteTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("opti-flight-home-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class Clock : TimeProvider
    {
        long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddYears(55).AddTicks(GetTimestamp());
        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    private sealed class Provider(Clock clock) : IMonitoringService
    {
        private readonly Channel<TaskCompletionSource> _started = Channel.CreateUnbounded<TaskCompletionSource>();
        public int Calls;
        public async Task<MonitoringResult> RunAsync(MonitoringDuration duration, IProgress<MonitoringProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Assert.Equal(MonitoringDuration.Minutes5, duration);
            Interlocked.Increment(ref Calls);
            var start = clock.GetUtcNow();
            var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _started.Writer.TryWrite(complete);
            await complete.Task.WaitAsync(cancellationToken);
            clock.Advance(TimeSpan.FromMinutes(5));
            var rows = new[] { MonitoringMetric.CpuPercent, MonitoringMetric.MemoryUsedPercent, MonitoringMetric.CommitUsedPercent }
                .Select(m => new MonitoringMetricSummary(m, MonitoringAvailability.Available, 60, 0, 0, 0, 20, 40, 60, 100)).ToArray();
            return new(duration, start, clock.GetUtcNow(), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5), 60, 60, 0, false, rows);
        }
        public Task<TaskCompletionSource> NextAsync() => _started.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4));
    }

    private (MainViewModel Main, ViewModelTests.FakeServices Host, Provider Provider) Make()
    {
        var clock = new Clock(); var provider = new Provider(clock);
        var host = new ViewModelTests.FakeServices(_dir, "desktop-rtx", _ => throw new InvalidOperationException("No benchmark"))
        { SystemMonitoring = provider, MonitoringClock = clock, Confirm = (_, _) => throw new InvalidOperationException("A read-only route must not ask for consent") };
        host.Settings.StartupPassiveObservation = true;
        host.Settings.ExcludedFixIds = host.Workflow.Catalog.Select(f => f.Id).ToList();
        return (new MainViewModel(host), host, provider);
    }

    private static async Task UntilAsync(Func<bool> ready)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (!ready()) await Task.Delay(10, limit.Token);
    }

    private static HomeViewModel.PrimaryActionCard Card(MainViewModel main, string title)
    {
        var card = Assert.IsType<HomeViewModel.PrimaryActionCard>(title=="Ускорить"?main.Home.PrimaryAction:main.Home.NextAction);
        Assert.Equal(title, card.Title);
        return card;
    }

    [Fact]
    public async Task PassiveHomeRepeatedReviewAndCanExecuteReadReusesExactSnapshotWithoutNewWork()
    {
        var (main, host, provider) = Make(); var quick = main.QuickMonitor;
        try
        {
            quick.StartStartupObservation(); (await provider.NextAsync()).TrySetResult();
            await UntilAsync(() => main.Home.NextAction?.Title == "Посмотреть наблюдения");
            using var hold = Assert.IsAssignableFrom<IDisposable>(await quick.SuspendStartupObservationAsync());
            var card = Card(main, "Посмотреть наблюдения");
            for (int i = 0; i < 200; i++)
            {
                _ = quick.HasFlightRecorderHistory;
                _ = quick.OpenFlightRecorderSummaryCommand.CanExecute(null);
                _ = main.Home.ExecuteNextCommand.CanExecute(card);
            }
            int accepted = 0;
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10_000; i++)
            {
                if (quick.HasFlightRecorderHistory && quick.OpenFlightRecorderSummaryCommand.CanExecute(null) &&
                    main.Home.ExecuteNextCommand.CanExecute(card)) accepted++;
            }
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Console.WriteLine($"OWN_FLIGHT_HOME_ROUTE_BYTES={bytes};iterations=10000");
            Assert.Equal(10_000, accepted);
            Assert.InRange(bytes, 0, 4096);
            Assert.Equal(1, provider.Calls);
            Assert.True(main.Home.ExecuteNextCommand.CanExecute(card));
            await main.Home.ExecuteNextCommand.ExecuteAsync(card);
            Assert.Contains("60/60", quick.FlightRecorderSummaryText);
            Assert.Equal(1, provider.Calls); Assert.Equal(0, host.MonitoringAnalyses);
            Assert.Empty(host.Journal.GetAll()); Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
        }
        finally { quick.Shutdown(); }
    }

    [Fact]
    public async Task HomeUsesCompletedBackgroundHistoryOnceThenSeparateReadOnlyAnalysisWithoutAnotherScan()
    {
        var (main, host, provider) = Make(); var quick = main.QuickMonitor;
        try
        {
            var cold = Card(main, "Ускорить");
            Assert.False(main.Home.ShowSecondaryBrain);
            quick.StartStartupObservation();
            (await provider.NextAsync()).TrySetResult();
            await UntilAsync(() => main.Home.NextAction?.Title == "Посмотреть наблюдения");
            using var hold = Assert.IsAssignableFrom<IDisposable>(await quick.SuspendStartupObservationAsync());
            var historical = Card(main, "Посмотреть наблюдения");
            Assert.Equal("Фон собрал данные", historical.Heading);
            Assert.False(main.Home.ShowSecondaryBrain);
            Assert.True(main.Home.ExecutePrimaryCommand.CanExecute(cold));
            Assert.Same(cold,main.Home.PrimaryAction);
            int approvals = 0;
            host.Confirm = (_, text) =>
            {
                approvals++;
                Assert.Contains("пяти минут", text);
                return Task.FromResult(false);
            };
            await main.Home.ExecuteNextCommand.ExecuteAsync(cold); // fixed primary token cannot dispatch as secondary
            Assert.Null(quick.FlightRecorderSummaryText);
            Assert.Equal(0, approvals);
            // Permanent primary reaches the same explicit consent; decline does not start it.
            Assert.True(main.Home.ExecutePrimaryCommand.CanExecute(cold));
            await main.Home.ExecutePrimaryCommand.ExecuteAsync(cold);
            Assert.Equal(1, approvals);
            Assert.Equal(1, provider.Calls);
            Assert.Null(quick.FlightRecorderSummaryText);
            // The original Brain consent temporarily disables CanStart. The
            // displayed immutable card is reconstructed when consent closes,
            // even though the exact retained observation is unchanged.
            var renewed = Card(main, "Посмотреть наблюдения");
            Assert.NotSame(historical, renewed);
            Assert.Equal(historical.Title, renewed.Title);
            Assert.Equal(historical.Heading, renewed.Heading);
            Assert.Equal(historical.Hint, renewed.Hint);
            Assert.Equal(1, provider.Calls); // same accepted observation, no new provider call
            Assert.False(main.Home.ExecuteNextCommand.CanExecute(historical));
            Assert.False(main.Home.ExecutePrimaryCommand.CanExecute(historical));

            // An already-open shell summary must remain open (not toggle closed) on the main action.
            quick.OpenFlightRecorderSummaryCommand.Execute(null);
            Assert.NotNull(quick.FlightRecorderSummaryText);
            host.Confirm = (_, _) => throw new InvalidOperationException("History is not consent");
            Assert.True(main.Home.ExecuteNextCommand.CanExecute(renewed));
            await main.Home.ExecuteNextCommand.ExecuteAsync(renewed);
            Assert.Same(main.Home, main.CurrentPage);
            Assert.Contains("60/60", quick.FlightRecorderSummaryText);
            Assert.Contains("Без кадров игры", quick.FlightRecorderSummaryText);
            Assert.Null(main.Session); Assert.False(quick.HasResult); Assert.False(quick.HasReviewPlan);
            Assert.Null(quick.LastBrainDecision);
            Assert.Equal(1, provider.Calls); Assert.Equal(0, host.MonitoringAnalyses);
            var next = Card(main, "Проверить настройки");
            Assert.False(main.Home.ShowSecondaryBrain);
            Assert.False(main.Home.ShowSecondaryAnalyze);
            Assert.False(main.Home.ExecuteNextCommand.CanExecute(renewed));
            Assert.False(main.Home.ExecutePrimaryCommand.CanExecute(renewed));

            // A later accepted passive window does not force the user to reopen history again.
            hold.Dispose();
            var secondWindow = await provider.NextAsync();
            secondWindow.TrySetResult();
            await UntilAsync(() => quick.RecentFlightRecorderContextForBrain()?.EndedUtc == DateTimeOffset.UnixEpoch.AddYears(55).AddMinutes(10));
            using var secondHold = Assert.IsAssignableFrom<IDisposable>(await quick.SuspendStartupObservationAsync());
            Assert.Same(next, main.Home.NextAction);
            Assert.Contains("60/60", quick.FlightRecorderSummaryText); // opening-time immutable summary
            Assert.Equal(2, provider.Calls);
            await main.Home.ExecuteNextCommand.ExecuteAsync(next);
            Assert.Same(main.Analysis, main.CurrentPage);
            var owner = Assert.IsType<TuneSession>(main.Session);
            Assert.False(owner.MonitoringReviewOnly || owner.BrainReviewOnly);
            Assert.Empty(owner.SelectedFixIds); Assert.Empty(owner.AppliedFixIds);
            Assert.Empty(owner.Before); Assert.Empty(owner.After);
            Assert.Equal(2, provider.Calls); Assert.Equal(0, host.MonitoringAnalyses);
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
            Assert.False(host.Restarted); Assert.Empty(host.Opened);
#if DEV
            Assert.Equal(1, host.DevStandaloneAnalyses);
            Assert.Empty(host.DevMonitoringReceipts);
#endif
        }
        finally { quick.Shutdown(); }
    }

    [Fact]
    public async Task ReplacedHistoryOrOwnerCannotOpenAnObsoleteHomeCard()
    {
        var (main, host, provider) = Make(); var quick = main.QuickMonitor;
        try
        {
            _ = Card(main, "Ускорить");
            quick.StartStartupObservation();
            (await provider.NextAsync()).TrySetResult();
            await UntilAsync(() => main.Home.NextAction?.Title == "Посмотреть наблюдения");
            var first = Card(main, "Посмотреть наблюдения");
            using (var hold = Assert.IsAssignableFrom<IDisposable>(await quick.SuspendStartupObservationAsync()))
            {
                // Capture first immutable token, then allow one fresh accepted window.
            }
            (await provider.NextAsync()).TrySetResult();
            await UntilAsync(() => main.Home.NextAction is not null && !ReferenceEquals(main.Home.NextAction, first));
            using var secondHold = Assert.IsAssignableFrom<IDisposable>(await quick.SuspendStartupObservationAsync());
            var current = Card(main, "Посмотреть наблюдения");
            Assert.NotSame(first, current);
            int approvals = 0;
            host.Confirm = (_, _) => { approvals++; return Task.FromResult(false); };
            await main.Home.ExecuteNextCommand.ExecuteAsync(first);
            await main.Home.ExecutePrimaryCommand.ExecuteAsync(first);
            Assert.Equal(0, approvals);
            Assert.Null(quick.FlightRecorderSummaryText);
            Assert.Equal(2, provider.Calls);
            Assert.Same(current, main.Home.NextAction);

            // Process/session context replacement closes the old recorder. An
            // owner round-trip cannot resurrect its abandoned review card.
            main.Session = new TuneSession { Profile = host.Profile, Stage = SessionStage.AwaitingReboot, RebootRequired = true };
            Assert.False(quick.HasFlightRecorderHistory);
            Assert.NotEqual("Посмотреть наблюдения", main.Home.NextAction?.Title);
            main.Session = null;
            Assert.Equal("Ускорить", main.Home.PrimaryAction?.Title);
            await main.Home.ExecuteNextCommand.ExecuteAsync(current);
            Assert.Null(quick.FlightRecorderSummaryText);
            Assert.Null(main.Session); Assert.False(quick.HasReviewPlan);
            Assert.Empty(host.Journal.GetAll()); Assert.Equal(2, provider.Calls);
        }
        finally { quick.Shutdown(); }
    }

    [Fact]
    public void PermanentMainAndBackgroundNextUseSeparateExactImmutableCards()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName,"src","Opti.App"))) root = root.Parent;
        Assert.NotNull(root);
        var view = XDocument.Load(Path.Combine(root.FullName,"src","Opti.App","Views","HomeView.xaml"));
        var next = Assert.Single(view.Descendants(), x => (string?)x.Attribute("AutomationProperties.AutomationId") == "HomeNextAction");
        Assert.Equal("{StaticResource LinkButton}",(string?)next.Attribute("Style"));
        Assert.Equal("{Binding DataContext.ExecuteNextCommand, RelativeSource={RelativeSource AncestorType={x:Type UserControl}}}",(string?)next.Attribute("Command"));
        Assert.Equal("{Binding}",(string?)next.Attribute("CommandParameter"));
        Assert.Contains(next.Ancestors(),x=>(string?)x.Attribute("Content")=="{Binding NextAction}");
        Assert.DoesNotContain(view.Descendants(), x => (string?)x.Attribute("AutomationProperties.AutomationId") == "HomeOptionalBrain");
        Assert.Single(view.Descendants(), x => (string?)x.Attribute("Style") == "{StaticResource HomePrimaryButton}");
        Assert.DoesNotContain(view.Descendants(), x => (string?)x.Attribute("Command") == "{Binding Main.QuickMonitor.StartBrainCommand}");
    }
}
