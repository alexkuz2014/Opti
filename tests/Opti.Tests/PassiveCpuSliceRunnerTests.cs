using System.Security.Cryptography;
using Opti.Workflow.Adaptive;

namespace Opti.Tests;

public sealed class PassiveCpuSliceRunnerTests
{
    private const long Ms = TimeSpan.TicksPerMillisecond;
    private sealed class Clock : TimeProvider
    {
        internal long Now = 10 * TimeSpan.TicksPerSecond;
        internal long Frequency = TimeSpan.TicksPerSecond;
        internal bool ThrowRead, ThrowFrequency;
        public override long TimestampFrequency => ThrowFrequency ? throw new InvalidOperationException("synthetic frequency") : Frequency;
        public override long GetTimestamp() => ThrowRead ? throw new InvalidOperationException("synthetic clock") : Now;
        internal void Move(long ticks) => Now += ticks;
    }
    private sealed class Meter : IPassiveCpuThreadMeter
    {
        internal uint Id = 13;
        internal long Cpu;
        internal bool Available = true;
        internal Action? OnRead;
        public PassiveCpuThreadReading? ReadCurrent()
        { OnRead?.Invoke(); return Available ? new(Id, Cpu) : null; }
    }
    private sealed class Work(Clock clock, Meter meter, int units = 500) : IPassiveCpuWork
    {
        public int RemainingUnits { get; private set; } = units;
        internal int Calls;
        internal long CpuPerUnit = Ms / 4, WallPerUnit = Ms / 4;
        internal Action? During;
        internal int? Returned;
        public int RunUnits(int maximumUnits)
        {
            Calls++;
            int n = Math.Min(RemainingUnits, maximumUnits);
            clock.Move(n * WallPerUnit); meter.Cpu += n * CpuPerUnit;
            RemainingUnits -= n;
            During?.Invoke();
            return Returned ?? n;
        }
    }
    private sealed class Fixture
    {
        internal readonly Clock Clock = new();
        internal readonly Meter Meter = new();
        internal readonly Work Work;
        internal readonly PassiveCpuSliceRunner Runner;
        internal Fixture()
        {
            Work = new(Clock, Meter);
            Runner = new(Clock, Meter, Work);
        }
        internal PassiveCpuWindow Window(long sequence = 1, int busyPercent = 50, bool admitted = true,
            long ceiling = 30 * Ms) => new(sequence, Clock.Now - 1000 * Ms, Clock.Now, 4,
            4 * 1000 * Ms * busyPercent / 100, PassiveCpuWindowScope.CompleteSingleProcessorGroup, admitted, ceiling);
        internal PassiveCpuWindow Next(long sequence, int busyPercent = 50, bool admitted = true, long ceiling = 30 * Ms)
        { Clock.Move(1000 * Ms); return Window(sequence, busyPercent, admitted, ceiling); }
    }

    [Fact]
    public void LiveHeadroomChangesRealWorkRateNoCatchupOrAutomaticReplay()
    {
        var f = new Fixture();
        Assert.Equal(PassiveCpuSliceState.Unavailable, f.Runner.TryRun().State);
        Assert.Equal(0, f.Work.Calls);
        Assert.Equal(30 * Ms, f.Runner.Accept(f.Window()).RemainingBudgetTicks);
        var first = f.Runner.TryRun();
        Assert.Equal(1, first.UnitsCompleted);
        Assert.Equal(Ms / 4, first.ThreadCpuTicks);
        Assert.False(first.CanClaimPerformanceEffect);
        var second = f.Runner.TryRun();
        Assert.True(second.UnitsCompleted > 1);
        Assert.InRange(second.ChargedTicks!.Value, 1L, PassiveCpuSliceRunner.SliceMaximumTicks);
        int calls = f.Work.Calls;
        Assert.Equal(PassiveCpuSliceState.NoSlack, f.Runner.Accept(f.Next(2, 95)).State);
        Assert.Equal(PassiveCpuSliceState.NoSlack, f.Runner.TryRun().State);
        Assert.Equal(calls, f.Work.Calls);
        Assert.Equal(3 * Ms, f.Runner.Accept(f.Next(3, 50, ceiling: 3 * Ms)).RemainingBudgetTicks);
        var shaped = f.Runner.TryRun();
        Assert.True(shaped.UnitsCompleted > 0);
        Assert.True(shaped.RemainingBudgetTicks < 3 * Ms);
        // Replaying the same observation must not resurrect even the leftover budget.
        Assert.Equal(PassiveCpuSliceState.Unavailable, f.Runner.Accept(f.Window(3)).State);
        Assert.Equal(0, f.Runner.TryRun().RemainingBudgetTicks);
        Assert.Equal(PassiveCpuSliceState.AdmissionDenied, f.Runner.Accept(f.Next(4, admitted:false)).State);
        Assert.Equal(PassiveCpuSliceState.AdmissionDenied, f.Runner.TryRun().State);
    }

    [Fact]
    public void ClockStalenessOverlappingWindowsAndMalformedScopeDoNotAuthorizeWork()
    {
        var f = new Fixture();
        var initial = f.Window();
        Assert.Equal(PassiveCpuSliceState.Ready, f.Runner.Accept(initial).State);
        f.Clock.Move(2001 * Ms);
        Assert.Equal(PassiveCpuSliceState.Stale, f.Runner.TryRun().State);
        Assert.Equal(0, f.Work.Calls);
        var future = f.Window(2) with { Started = f.Clock.Now + 1000 * Ms, Ended = f.Clock.Now + 2000 * Ms };
        Assert.Equal(PassiveCpuSliceState.Stale, f.Runner.Accept(future).State);
        Assert.Equal(PassiveCpuSliceState.Ready, f.Runner.Accept(f.Next(3)).State);
        Assert.Equal(PassiveCpuSliceState.Unavailable, f.Runner.Accept(f.Window(4)).State); // overlaps prior window
        Assert.Equal(PassiveCpuSliceState.Unavailable, f.Runner.Accept(f.Next(5) with { Scope = PassiveCpuWindowScope.Unknown }).State);
        Assert.Equal(PassiveCpuSliceState.Unavailable, f.Runner.Accept(f.Next(6) with { LogicalProcessors = 65 }).State);
        Assert.Equal(PassiveCpuSliceState.Unavailable, f.Runner.Accept(f.Next(7) with { BusyCpuTicks = long.MaxValue }).State);
        Assert.Equal(PassiveCpuSliceState.Unavailable, f.Runner.Accept(f.Next(8) with { OwnerCeilingTicks = -1 }).State);
        Assert.Equal(0, f.Work.Calls);
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("thread-change")]
    [InlineData("counter-regression")]
    [InlineData("invalid-progress")]
    [InlineData("overrun")]
    public void UnknownOrNoncooperativeWorkFailsClosedWithoutRetry(string scenario)
    {
        var f = new Fixture();
        f.Runner.Accept(f.Window());
        var expected = PassiveCpuSliceState.MeterUnavailable;
        switch (scenario)
        {
            case "unavailable": f.Meter.Available = false; break;
            case "thread-change": f.Work.During = () => f.Meter.Id++; break;
            case "counter-regression": f.Meter.Cpu = 100 * Ms; f.Work.During = () => f.Meter.Cpu = 0; break;
            case "invalid-progress": f.Work.Returned = int.MaxValue; expected = PassiveCpuSliceState.InvalidProgress; break;
            case "overrun": f.Work.WallPerUnit = 5 * Ms; expected = PassiveCpuSliceState.Overrun; break;
        }
        var result = f.Runner.TryRun();
        Assert.Equal(expected, result.State);
        Assert.Equal(0, result.RemainingBudgetTicks);
        Assert.False(result.CanClaimPerformanceEffect);
        int calls = f.Work.Calls;
        Assert.Equal(scenario == "unavailable" ? 0 : 1, calls);
        Assert.Equal(PassiveCpuSliceState.Stopped, f.Runner.Accept(f.Next(2)).State);
        Assert.Equal(PassiveCpuSliceState.Stopped, f.Runner.TryRun().State);
        Assert.Equal(calls, f.Work.Calls);
    }

    [Fact]
    public void WallDelayChargedSeparatelyAndConcurrentOwnerUpdateRevokesAfterActualDrain()
    {
        var f = new Fixture();
        f.Work.CpuPerUnit = 0; // Coarse thread clock, never turned into free budget.
        f.Work.WallPerUnit = Ms;
        f.Runner.Accept(f.Window());
        f.Work.During = () =>
        {
            Assert.Equal(PassiveCpuSliceState.Busy, f.Runner.TryRun().State);
            Assert.Equal(PassiveCpuSliceState.Busy, f.Runner.Accept(f.Window(2)).State);
        };
        var result = f.Runner.TryRun();
        Assert.Equal(0, result.ThreadCpuTicks);
        Assert.Equal(Ms, result.WallTicks);
        Assert.Equal(Ms, result.ChargedTicks);
        Assert.Equal(PassiveCpuSliceState.OwnerUpdatePending, result.State);
        Assert.Equal(0, result.RemainingBudgetTicks);
        Assert.Equal(PassiveCpuSliceState.OwnerUpdatePending, f.Runner.TryRun().State);
        Assert.Equal(1, f.Work.Calls);
        f.Work.During = null;
        Assert.Equal(PassiveCpuSliceState.Ready, f.Runner.Accept(f.Next(2)).State);
        Assert.Equal(PassiveCpuSliceState.Progress, f.Runner.TryRun().State);
        Assert.Equal(2, f.Work.Calls);
    }

    [Fact]
    public void LocalClockRegressionWithinFreshIntervalCannotResurrectCredit()
    {
        var f = new Fixture();
        f.Runner.Accept(f.Window());
        f.Clock.Move(1900 * Ms);
        Assert.Equal(PassiveCpuSliceState.Progress, f.Runner.TryRun().State);
        f.Clock.Move(-1800 * Ms); // Still within TTL, but regressed relative to actual reads.
        Assert.Equal(PassiveCpuSliceState.ClockInvalid, f.Runner.TryRun().State);
        Assert.Equal(1, f.Work.Calls);
        Assert.Equal(PassiveCpuSliceState.Stopped, f.Runner.Accept(f.Next(2)).State);
    }

    [Theory]
    [InlineData("regression-accept")]
    [InlineData("frequency-accept")]
    [InlineData("frequency-run")]
    [InlineData("throw-accept")]
    [InlineData("meter-regression")]
    [InlineData("meter-frequency")]
    [InlineData("meter-clock-exception")]
    public void InvalidLocalClockBeforeWorkStopsWithoutInvokingCallback(string scenario)
    {
        var f = new Fixture();
        f.Runner.Accept(f.Window());
        PassiveCpuSliceReceipt result;
        switch (scenario)
        {
            case "regression-accept": f.Clock.Move(-1); result = f.Runner.Accept(f.Window(2)); break;
            case "frequency-accept": f.Clock.Frequency *= 2; result = f.Runner.Accept(f.Window(2)); break;
            case "frequency-run": f.Clock.Frequency *= 2; result = f.Runner.TryRun(); break;
            case "throw-accept": f.Clock.ThrowFrequency = true; result = f.Runner.Accept(f.Window(2)); break;
            case "meter-regression": f.Meter.OnRead = () => f.Clock.Move(-1); result = f.Runner.TryRun(); break;
            case "meter-frequency": f.Meter.OnRead = () => f.Clock.Frequency *= 2; result = f.Runner.TryRun(); break;
            default: f.Meter.OnRead = () => f.Clock.ThrowRead = true; result = f.Runner.TryRun(); break;
        }
        Assert.Equal(PassiveCpuSliceState.ClockInvalid, result.State);
        Assert.Equal(0, result.RemainingBudgetTicks);
        Assert.Equal(0, f.Work.Calls);
        Assert.Equal(PassiveCpuSliceState.Stopped, f.Runner.TryRun().State);
    }

    [Theory]
    [InlineData("regression")]
    [InlineData("frequency")]
    [InlineData("exception")]
    [InlineData("after-meter")]
    public void InvalidClockAfterActualWorkReportsProgressButNoFreshChargeOrCredit(string scenario)
    {
        var f = new Fixture();
        f.Runner.Accept(f.Window());
        switch (scenario)
        {
            case "regression": f.Work.During = () => f.Clock.Move(-2 * Ms); break;
            case "frequency": f.Work.During = () => f.Clock.Frequency *= 2; break;
            case "exception": f.Work.During = () => f.Clock.ThrowRead = true; break;
            default: f.Meter.OnRead = () => { if (f.Work.Calls > 0) f.Clock.ThrowFrequency = true; }; break;
        }
        var result = f.Runner.TryRun();
        Assert.Equal(PassiveCpuSliceState.ClockInvalid, result.State);
        Assert.Equal(1, result.UnitsCompleted);
        Assert.Equal(Ms / 4, result.ThreadCpuTicks);
        Assert.Null(result.WallTicks);
        Assert.Null(result.ChargedTicks);
        Assert.Equal(0, result.RemainingBudgetTicks);
        Assert.False(result.CanClaimPerformanceEffect);
        Assert.Equal(PassiveCpuSliceState.Stopped, f.Runner.TryRun().State);
        Assert.Equal(1, f.Work.Calls);
    }

    [Fact]
    public void CancellationBeforeAndDuringSliceRetiresCurrentCreditWithoutRepeatingWork()
    {
        var f = new Fixture();
        using var cts = new CancellationTokenSource(); cts.Cancel();
        f.Runner.Accept(f.Window());
        Assert.Equal(PassiveCpuSliceState.Cancelled, f.Runner.TryRun(cts.Token).State);
        Assert.Equal(0, f.Work.Calls);
        using var during = new CancellationTokenSource();
        f.Runner.Accept(f.Next(2)); f.Work.During = during.Cancel;
        var result = f.Runner.TryRun(during.Token);
        Assert.Equal(PassiveCpuSliceState.Cancelled, result.State);
        Assert.Equal(1, result.UnitsCompleted);
        Assert.Equal(0, result.RemainingBudgetTicks);
        Assert.Equal(PassiveCpuSliceState.Cancelled, f.Runner.TryRun().State);
        Assert.Equal(1, f.Work.Calls);
    }

    private sealed class TimedDigest(PassiveCpuDigestWork digest, Clock clock, Meter meter) : IPassiveCpuWork
    {
        public int RemainingUnits => digest.RemainingUnits;
        public int RunUnits(int maximumUnits)
        {
            int units = digest.RunUnits(maximumUnits);
            clock.Move(units * Ms / 4); meter.Cpu += units * Ms / 4;
            return units;
        }
    }

    [Fact]
    public void ActualIncrementalSha256CompletesWithoutLosingDataOrWorkingDuringDeniedWindow()
    {
        var bytes = Enumerable.Range(0, PassiveCpuDigestWork.UnitBytes * 53 + 7).Select(i => (byte)(i % 251)).ToArray();
        using var digest = new PassiveCpuDigestWork(bytes);
        var f = new Fixture();
        var runner = new PassiveCpuSliceRunner(f.Clock, f.Meter, new TimedDigest(digest, f.Clock, f.Meter));
        Assert.Throws<InvalidOperationException>(() => digest.Finish());
        runner.Accept(f.Window());
        Assert.Equal(1, runner.TryRun().UnitsCompleted);
        int pending = digest.RemainingUnits;
        runner.Accept(f.Next(2, 99));
        Assert.Equal(PassiveCpuSliceState.NoSlack, runner.TryRun().State);
        Assert.Equal(pending, digest.RemainingUnits);
        runner.Accept(f.Next(3));
        for (int i = 0; i < 100 && digest.RemainingUnits > 0; i++)
        {
            var r = runner.TryRun();
            Assert.Contains(r.State, new[] { PassiveCpuSliceState.Progress, PassiveCpuSliceState.Completed });
        }
        Assert.Equal(0, digest.RemainingUnits);
        Assert.Equal(SHA256.HashData(bytes), digest.Finish());
        Assert.Throws<InvalidOperationException>(() => digest.Finish());
    }

    [Fact]
    public void WindowsMeterDoesNotFabricateCpuTimeOnNonWindows()
    {
        if (!OperatingSystem.IsWindows()) Assert.Null(new PassiveCpuWindowsThreadMeter().ReadCurrent());
    }
}
