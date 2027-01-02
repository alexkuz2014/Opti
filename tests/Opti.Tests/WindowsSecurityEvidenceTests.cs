using Opti.Analysis.Collectors;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

[Collection("Owned security reader lifetime")]
public sealed class WindowsSecurityEvidenceTests
{
    private static readonly DateTimeOffset Through = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(0, 0, SecurityCenterAntivirusHealth.Good)]
    [InlineData(0, 1, SecurityCenterAntivirusHealth.NotMonitored)]
    [InlineData(0, 2, SecurityCenterAntivirusHealth.Poor)]
    [InlineData(0, 3, SecurityCenterAntivirusHealth.Snoozed)]
    public void OnlyDocumentedSuccessfulCenterStatusIsEvidence(int hr, int value, SecurityCenterAntivirusHealth health)
        => Assert.Equal(new SecurityCenterEvidence(SecurityEvidenceCoverage.Complete, health), WindowsSecurityEvidence.ClassifyCenter(hr, value));

    [Theory]
    [InlineData(1, 2)] // WSC service stopped -> S_FALSE + synthetic POOR is not observed health.
    [InlineData(-1, 0)]
    [InlineData(0, -1)]
    [InlineData(0, 4)]
    public void UnknownCenterStatusIsNotPoorOrGood(int hr, int value)
        => Assert.Equal(new SecurityCenterEvidence(SecurityEvidenceCoverage.Unavailable, null), WindowsSecurityEvidence.ClassifyCenter(hr, value));

    [Fact]
    public void OnlyCurrentDefenderEvidenceIsProjectedNotRecentHistory()
    {
        var projected = WindowsSecurityEvidence.ProjectDefender(new(DateOnly.FromDateTime(Through.Date), true, false, 1, 17), false);
        Assert.Equal(new DefenderCurrentEvidence(SecurityEvidenceCoverage.Complete, true, false, 1), projected);
        Assert.Equal(new DefenderCurrentEvidence(SecurityEvidenceCoverage.Complete, true, true, 0),
            WindowsSecurityEvidence.ProjectDefender(new(DateOnly.FromDateTime(Through.Date), true, true, 0, null), false));
        Assert.Equal(new DefenderCurrentEvidence(SecurityEvidenceCoverage.Partial, true, null, null),
            WindowsSecurityEvidence.ProjectDefender(new(DateOnly.FromDateTime(Through.Date), true, null, 257, null), false));
        Assert.Equal(new DefenderCurrentEvidence(SecurityEvidenceCoverage.Unavailable, null, null, null),
            WindowsSecurityEvidence.ProjectDefender(null, false));
        Assert.Equal(new DefenderCurrentEvidence(SecurityEvidenceCoverage.Cancelled, null, null, null),
            WindowsSecurityEvidence.ProjectDefender(new(DateOnly.FromDateTime(Through.Date), true, true, 3, null), true));
    }

    private static WindowsSecurityEvidence.EventObservation Event(int id, DateTimeOffset? at = null, bool provider = true)
        => new(id, at ?? Through, provider);
    private static DefenderEventEvidence Read(params WindowsSecurityEvidence.EventObservation[] rows)
        => WindowsSecurityEvidence.SummarizeEvents(Through, () => rows, CancellationToken.None);

    [Fact]
    public void Exact24HourRetainedWindowCountsOnlyFixedEventClasses()
    {
        var result = Read(Event(1116, Through.AddHours(-24)), Event(1116), Event(1117), Event(1118), Event(1119),
            Event(1116, Through.AddHours(-24).AddTicks(-1)), Event(1117, Through.AddTicks(1)));
        Assert.Equal(new DefenderEventEvidence(SecurityEvidenceCoverage.CompleteRetained, 2, 1, 2), result);
        Assert.Equal(new DefenderEventEvidence(SecurityEvidenceCoverage.CompleteRetained, 0, 0, 0), Read());
    }

    [Fact]
    public void MalformedOrUnexpectedMetadataNeverInventsZeroOrUsesUnexpectedEvent()
    {
        var result = Read(Event(1116), Event(1116, provider: false), Event(42), new(1117, null, true));
        Assert.Equal(new DefenderEventEvidence(SecurityEvidenceCoverage.Partial, 1, null, null), result);
        Assert.Equal(new DefenderEventEvidence(SecurityEvidenceCoverage.Partial, null, null, null), Read(Event(42)));
    }

    [Fact]
    public void ExactLimitRequiresOneBoundedProbeForEndOfSequence()
    {
        int calls = 0;
        var result = WindowsSecurityEvidence.SummarizeEvents(Through, () =>
            Enumerable.Range(1, 1000).Select(_ => { calls++; return Event(1116); }), CancellationToken.None);
        Assert.Equal(129, calls);
        Assert.Equal(new DefenderEventEvidence(SecurityEvidenceCoverage.LimitReached, 128, null, null), result);
        Assert.Equal(new DefenderEventEvidence(SecurityEvidenceCoverage.CompleteRetained, 128, 0, 0),
            Read(Enumerable.Repeat(Event(1116), 128).ToArray()));
    }

    [Fact]
    public void DeniedAndInterruptedSourcesCannotProduceFalseZero()
    {
        static IEnumerable<WindowsSecurityEvidence.EventObservation> Partial()
        {
            yield return Event(1117);
            throw new IOException("private fixture text");
        }
        Assert.Equal(new DefenderEventEvidence(SecurityEvidenceCoverage.AccessDenied, null, null, null),
            WindowsSecurityEvidence.SummarizeEvents(Through, () => throw new UnauthorizedAccessException("private fixture"), CancellationToken.None));
        Assert.Equal(new DefenderEventEvidence(SecurityEvidenceCoverage.Failed, null, 1, null),
            WindowsSecurityEvidence.SummarizeEvents(Through, Partial, CancellationToken.None));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Equal(new DefenderEventEvidence(SecurityEvidenceCoverage.Cancelled, null, null, null),
            WindowsSecurityEvidence.SummarizeEvents(Through, () => throw new InvalidOperationException("must not query"), cts.Token));
    }

    [Fact]
    public async Task CallerCanStopWaitingWithoutStartingAnotherHungNativeWorker()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowExit = new ManualResetEventSlim(false);
        using var cts = new CancellationTokenSource();
        var pending = WindowsSecurityEvidence.ReadBoundedAsync(_ =>
        {
            entered.SetResult();
            try
            {
                if (!allowExit.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException();
                return new(new(SecurityEvidenceCoverage.Complete, SecurityCenterAntivirusHealth.Good),
                    new(SecurityEvidenceCoverage.CompleteRetained, 0, 0, 0));
            }
            finally { done.SetResult(); }
        }, cts.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cts.Cancel();
            var stopped = await pending.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(SecurityEvidenceCoverage.Cancelled, stopped.Events.Coverage);
            bool called = false;
            var busy = await WindowsSecurityEvidence.ReadBoundedAsync(_ =>
            {
                called = true;
                throw new InvalidOperationException();
            }, CancellationToken.None);
            Assert.False(called);
            Assert.Equal(SecurityEvidenceCoverage.BudgetExceeded, busy.Center.Coverage);
            Assert.Null(busy.Center.Health);
        }
        finally
        {
            allowExit.Set();
            await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await new WindowsSecurityEvidence().WaitForQuietDrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task PreCancelledPublicReadDoesNotQueryPlatform()
    {
        using var cts = new CancellationTokenSource(); cts.Cancel();
        var result = await new WindowsSecurityEvidence().ReadAsync(cts.Token);
        Assert.Equal(SecurityEvidenceCoverage.Cancelled, result.Defender.Coverage);
        Assert.Null(result.Defender.ActiveTypes);
        Assert.Null(result.DefenderEvents24h.DetectionRecords);
    }
}
