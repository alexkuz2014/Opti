using Opti.Core.Stutter;
using Opti.Workflow.Game;

namespace Opti.Tests;

public sealed class StutterAttemptCoverageTests
{
    private static readonly StutterSample Quiet = new(0, 0, 0, 0, 0, 0, 8000, null, 0, null, 0);
    private static readonly StutterSample Spike = Quiet with { DpcPercent = 15 };
    private static readonly StutterSample Missing = new(null, null, null, null, null, null, null, null, null, null, null);

    private sealed class FakeSampler(Func<int, StutterSample> read) : IStutterSampler
    {
        public int Calls { get; private set; }
        public StutterSample Sample() => read(++Calls);
    }

    // Проверяем проход от опроса до находок. Ни реального ожидания, ни WMI, ETW или пробы пауз.
    private static Task<StutterResult> Check(FakeSampler sampler, int attempts, CancellationToken ct = default) =>
        StutterCheck.RunAsync(sampler, null, attempts, _ => false, 16000, null, ct, TimeSpan.Zero);

    [Theory]
    [InlineData(4, 0)]
    [InlineData(4, 76)]
    [InlineData(5, 95)]
    public async Task Exceptions_CannotLowerTheFivePercentThreshold(int spikes, int quiet)
    {
        StutterSample Read(int n, bool fail) => n <= spikes ? Spike : n <= spikes + quiet ? Quiet
            : fail ? throw new TimeoutException() : Missing;
        var unavailable = await Check(new FakeSampler(n => Read(n, false)), 120);
        var sampler = new FakeSampler(n => Read(n, true));
        var failed = await Check(sampler, 120);

        Assert.Equal(120, sampler.Calls);
        Assert.Equal(spikes + quiet, failed.Info.Seconds);
        Assert.Empty(failed.Findings);
        Assert.Empty(failed.Info.Causes);
        Assert.Equal(unavailable.Info.CoverageNotes, failed.Info.CoverageNotes);
        Assert.Contains(failed.Info.CoverageNotes, note => note.Contains($"DPC {spikes + quiet}/120"));
    }

    [Fact]
    public async Task SixRecordedSpikesAtTheBoundary_AreNotErasedOrDilutedByMissingIntervals()
    {
        var result = await Check(new FakeSampler(n => n % 20 == 0 ? Spike : throw new InvalidOperationException()), 120);
        Assert.Equal(6, result.Info.Seconds);
        Assert.Contains(result.Info.CoverageNotes, note => note.Contains("DPC 6/120"));
        var cause = Assert.Single(result.Info.Causes);
        Assert.Equal(6, cause.Seconds);
        Assert.Contains("15 %", cause.Detail);
        Assert.Equal("STUTTER_DPC", Assert.Single(result.Findings).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingPolls_AreNotRecordedAsQuietSystemSamples(bool throws)
    {
        var result = await Check(new FakeSampler(_ => throws ? throw new UnauthorizedAccessException() : null!), 6);
        Assert.Equal(0, result.Info.Seconds);
        Assert.Empty(result.Findings);
        var quiet = await Check(new FakeSampler(_ => Quiet), 6);
        Assert.Equal(6, quiet.Info.Seconds);
        Assert.Empty(quiet.Info.CoverageNotes);
        Assert.Empty(quiet.Findings);
    }

    [Fact]
    public async Task Cancellation_DoesNotCreateSlotsForPollsNeverAttempted()
    {
        using var stop = new CancellationTokenSource();
        var sampler = new FakeSampler(n =>
        {
            if (n == 6) stop.Cancel();
            return n % 3 == 0 ? throw new TimeoutException() : Quiet;
        });
        var result = await Check(sampler, 120, stop.Token);
        Assert.Equal(6, sampler.Calls);
        Assert.Equal(4, result.Info.Seconds);
        Assert.Contains(result.Info.CoverageNotes, note => note.Contains("DPC 4/6"));
        Assert.Empty(result.Findings);
    }
}
