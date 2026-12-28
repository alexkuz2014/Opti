using Opti.Core.Profile;
using Opti.Core.Stutter;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class StutterCaptureReviewTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("opti-stutter-review-").FullName;
    private readonly ViewModelTests.FakeServices _services;
    public StutterCaptureReviewTests() => _services = new ViewModelTests.FakeServices(_dir, "gta-majestic-pc", _ => 8.0);
    public void Dispose() => Directory.Delete(_dir, true);

    private static StutterSample Quiet() => new(30, 1, 1, 4, 0, 100, 8000, "game", 10, null, 0);

    private sealed class Sampler(bool fail = false) : IStutterSampler
    {
        public int Calls;
        public StutterSample Sample()
        {
            Interlocked.Increment(ref Calls);
            return fail ? throw new IOException("Недоступно") : Quiet();
        }
    }

    // Имитируем неотменяемое чтение одного счётчика. Никаких обращений к WMI, ETW и системным процессам.
    private sealed class PendingRead : IStutterSampler
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public StutterSample Sample()
        {
            Interlocked.Increment(ref Calls);
            Started.TrySetResult();
            Release.Task.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
            return Quiet();
        }
    }

    private StutterViewModel Page(IStutterSampler? sampler, int seconds = 1)
    {
        _services.StutterSampler = sampler;
        var main = new MainViewModel(_services);
        main.Stutter.Seconds = seconds;
        main.Navigate(main.Stutter);
        return main.Stutter;
    }

    private static DpcLatencyInfo Spike(double duration = 1) => new()
    {
        DurationSec = duration,
        Drivers = { new DriverLatency { Driver = "test.sys", DpcCount = 2, MaxDpcUs = 1800 } },
    };

    [Fact]
    public void LegacyStartAndRepeatLabelsIdentifySystemObservationAndOptionalDpcSource()
    {
        var page = Page(null, 60);
        Assert.Equal("Начать системный опрос · 60 с", page.StartText);
        page.Headline = "Синтетическое наблюдение";
        Assert.Equal("Повторить системный опрос · 60 с", page.StartText);
        var unavailable = StutterSource.DriverTrace(null, 60);
        Assert.Equal("Отдельная запись длительности DPC/ISR", unavailable.Title);
        Assert.True(unavailable.Incomplete);
        var observed = StutterSource.DriverTrace(Spike(60), 60);
        Assert.Equal(unavailable.Title, observed.Title);
        Assert.Contains("не время кадра", observed.Detail);
    }

    [Fact]
    public async Task DoubleStartAndStop_DrainOriginalReadBeforeRetry_NoSidebarOverlap()
    {
        var sampler = new PendingRead();
        _services.Dpc = Spike();
        var page = Page(sampler, 60);
        var run = page.StartCommand.ExecuteAsync(null);
        try
        {
            await sampler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(page.IsRunning);
            Assert.False(page.StartCommand.CanExecute(null));
            Assert.True(page.CancelCommand.CanExecute(null));
            await page.StartCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(1, sampler.Calls);
            page.Main.NavigateToCommand.Execute(page.Main.Nav[0]);
            Assert.Same(page, page.Main.CurrentPage);

            page.CancelCommand.Execute(null);
            page.CancelCommand.Execute(null);
            Assert.True(page.IsStopping);
            Assert.True(page.IsRunning);
            Assert.False(page.CancelCommand.CanExecute(null));
            Assert.False(page.StartCommand.CanExecute(null));
            Assert.Contains("Останавливаем", page.Status);
            page.Main.NavigateToCommand.Execute(page.Main.Nav[0]);
            Assert.Same(page, page.Main.CurrentPage);
            await page.StartCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(1, sampler.Calls);
        }
        finally
        {
            page.CancelCommand.Execute(null);
            sampler.Release.TrySetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.False(page.IsRunning);
        Assert.False(page.IsStopping);
        Assert.Null(page.Status);
        Assert.Contains("остановлена", page.Summary);
        Assert.Empty(page.Sources);
        Assert.Empty(page.Findings);
        Assert.False(page.HasResult);
        Assert.True(page.StartCommand.CanExecute(null));
        Assert.Contains("Повторить", page.StartText);
        var retry = new Sampler();
        _services.StutterSampler = retry;
        _services.Dpc = null;
        page.Seconds = 1;
        await page.StartCommand.ExecuteAsync(null);
        Assert.Equal(1, retry.Calls);
        Assert.Empty(page.Findings);
        Assert.DoesNotContain("test.sys", page.Summary);
        Assert.Equal(100, page.Progress);
        page.Main.NavigateToCommand.Execute(page.Main.Nav[0]);
        Assert.Same(page.Main.Home, page.Main.CurrentPage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewSessionOrForcedNavigation_SuppressesLateTraceAndHiddenRetry(bool newSession)
    {
        var sampler = new PendingRead();
        _services.Dpc = Spike();
        var page = Page(sampler, 60);
        var run = page.StartCommand.ExecuteAsync(null);
        try
        {
            await sampler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (newSession) page.Main.Session = new TuneSession();
            else page.Main.Navigate(page.Main.Home);
            Assert.True(page.IsStopping);
        }
        finally
        {
            page.CancelCommand.Execute(null);
            sampler.Release.TrySetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Empty(page.Findings);
        Assert.Empty(page.Sources);
        Assert.Null(page.CaptureText);
        Assert.False(page.HasResult);
        Assert.Equal(newSession, page.StartCommand.CanExecute(null));
        if (!newSession)
        {
            await page.StartCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(1, sampler.Calls);
        }
    }

    [Fact]
    public async Task FrozenDuration_ExistingRunDoesNotUseTheNextRunsSampleCount()
    {
        var sampler = new PendingRead();
        _services.Dpc = Spike();
        var page = Page(sampler);
        var run = page.StartCommand.ExecuteAsync(null);
        try
        {
            await sampler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            page.Seconds = 12;
        }
        finally { sampler.Release.TrySetResult(); }
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, sampler.Calls);
        Assert.Contains("1 из 1", page.Sources[0].Reading);
        Assert.False(page.Sources[1].Incomplete);
        Assert.Contains("запрошено 1 с", page.CaptureText);
        Assert.Contains("12 с", page.StartText);
        Assert.True(page.HasFindings);
        page.Main.Session = new TuneSession();
        Assert.False(page.HasFindings);
        Assert.Null(page.Summary);
        Assert.Empty(page.Sources);
    }

    [Fact]
    public async Task MissingCountersButPartialTrace_PreservesOnlySupportedObservationAndSafeSteps()
    {
        _services.Dpc = Spike(0.2);
        _services.Dpc.Drivers.Add(new DriverLatency { Driver = "bad.sys", DpcCount = 2, MaxDpcUs = double.NaN });
        var page = Page(new Sampler(fail: true));
        await page.StartCommand.ExecuteAsync(null);
        Assert.True(page.HasResult);
        var finding = Assert.Single(page.Findings);
        Assert.Equal("DPC_LATENCY_HIGH", finding.Finding.Id);
        Assert.Contains("test.sys", Assert.Single(finding.Evidence));
        Assert.Contains("не доказывают", page.Headline);
        Assert.Contains("Не меняйте драйвер", page.NextStep);
        Assert.DoesNotContain("перегрузок системы не нашли", page.Summary);
        Assert.Collection(page.Sources,
            s => { Assert.True(s.Incomplete); Assert.Contains("0 из 1", s.Reading); },
            s => { Assert.True(s.Incomplete); Assert.Contains("1 из 2", s.Reading); Assert.Contains("короче", s.Detail); },
            s => { Assert.True(s.Incomplete); Assert.Contains("Нет данных", s.Reading); });
        Assert.Empty(_services.Opened);
        Assert.Empty(_services.Journal.GetAll());
    }

    [Fact]
    public async Task RecheckAvailability_DoesNotStartOrReuseAnUnavailableSampler()
    {
        var page = Page(null);
        Assert.False(page.IsAvailable);
        Assert.False(page.StartCommand.CanExecute(null));
        Assert.False(page.CancelCommand.CanExecute(null));
        var sampler = new Sampler();
        _services.StutterSampler = sampler;
        page.CheckAvailabilityCommand.Execute(null);
        Assert.True(page.IsAvailable);
        Assert.True(page.StartCommand.CanExecute(null));
        _services.StutterSampler = null;
        await page.StartCommand.ExecuteAsync(null);
        Assert.False(page.IsAvailable);
        Assert.False(page.StartCommand.CanExecute(null));
        Assert.Equal(0, sampler.Calls);
        Assert.False(page.IsRunning);
    }

    [Theory]
    [InlineData(double.NaN, 1, 100, 0)]
    [InlineData(double.PositiveInfinity, 1, 100, 0)]
    [InlineData(0, 1, 100, 0)]
    [InlineData(1, 0, 100, 0)]
    [InlineData(1, 1, 0, 0)]
    [InlineData(1, 1, double.NaN, 0)]
    [InlineData(1, 1, 100, -1)]
    [InlineData(0.001, 1, 1001, 0)]
    [InlineData(60, 1, 1000001, 0)]
    public void InvalidDriverRows_AreNotProofOfAUsableTrace(double seconds, long count, double dpc, double isr)
    {
        var trace = new DpcLatencyInfo
        {
            DurationSec = seconds,
            Drivers = { new DriverLatency { Driver = "test.sys", DpcCount = count, MaxDpcUs = dpc, MaxIsrUs = isr } },
        };
        var row = StutterSource.DriverTrace(trace, 60);
        Assert.True(row.Incomplete);
        Assert.DoesNotContain("строк с пиками", row.Reading);
        Assert.DoesNotContain("NaN", row.Reading);
        Assert.DoesNotContain("администратора", row.Detail);
    }

    [Fact]
    public void MissingEmptyAndIsrOnlyTraces_DoNotImplyZeroDpcOrDriverFault()
    {
        var missing = StutterSource.DriverTrace(null, 60);
        var empty = StutterSource.DriverTrace(new DpcLatencyInfo { DurationSec = 60 }, 60);
        Assert.True(missing.Incomplete);
        Assert.True(empty.Incomplete);
        Assert.NotEqual(missing.Reading, empty.Reading);
        Assert.Contains("не означает", empty.Detail);
        var trace = new DpcLatencyInfo
        {
            DurationSec = 60,
            Drivers = { new DriverLatency { Driver = "test.sys", DpcCount = 2, MaxIsrUs = 900 } },
        };
        var row = StutterSource.DriverTrace(trace, 60);
        Assert.False(row.Incomplete);
        Assert.Contains("1 из 1", row.Reading);
        Assert.Contains("не задержка ввода", row.Detail);
        Assert.DoesNotContain("0 мкс", row.Reading);
    }

    [Fact]
    public void CountersAndProbe_HaveIndependentDenominators_AndNoFrameClaims()
    {
        var samples = Enumerable.Repeat(Quiet() with { DiskBusyPercent = null }, 4).ToList();
        var info = StutterAnalyzer.Analyze(samples, _ => false, stalls: new StallSummary
        {
            Seconds = 2, Over4Ms = 3, Over16Ms = 1, MaxMs = 24,
        });
        var counters = StutterSource.Counters(info, 5);
        var probe = StutterSource.Probe(info.Stalls, 5);
        Assert.True(counters.Incomplete);
        Assert.Contains("4 из 5", counters.Reading);
        Assert.Contains("занятость дисков 0/4", counters.Detail);
        Assert.True(probe.Incomplete);
        Assert.Contains("За 2 с", probe.Reading);
        Assert.Contains("от 16 мс", probe.Reading);
        Assert.Contains("не время кадров", probe.Detail);
        Assert.DoesNotContain("из 5", probe.Reading);
    }
}
