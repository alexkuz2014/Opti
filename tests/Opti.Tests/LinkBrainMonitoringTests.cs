using System.Net.NetworkInformation;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;

namespace Opti.Tests;

public sealed class LinkBrainMonitoringTests
{
    private static LinkCounterSample Snapshot(long at, params (string Key, LinkCounters Counters)[] rows) =>
        LinkCounterSample.Capture(rows.ToDictionary(x => x.Key, x => x.Counters, StringComparer.Ordinal),
            at, at + 10, 1000);

    [Fact]
    public void SameManagedStatisticsObjectReadsFourOptionalFieldsAndKeepsStatus()
    {
        Assert.Equal((LinkCounterState.Captured, new LinkCounters(11, 12, 13, 14)),
            LinkCounterSample.Read(new Statistics()));
        Assert.Equal(LinkCounterState.Unavailable, LinkCounterSample.Read(new Statistics(new PlatformNotSupportedException())).State);
        Assert.Equal(LinkCounterState.Failed, LinkCounterSample.Read(new Statistics(new NetworkInformationException())).State);
        Assert.Equal(LinkCounterState.Unknown, LinkCounterSample.Read(new Statistics(firstCounter: -1)).State);
        Assert.Equal(LinkCounterState.Unavailable, LinkCounterSample.Read(() => throw new PlatformNotSupportedException()).State);
        Assert.Equal(LinkCounterState.Failed, LinkCounterSample.Read(() => throw new NetworkInformationException()).State);
        Assert.Equal(LinkCounterState.Unknown, LinkCounterSample.Read(() => new(-1, 0, 0, 0)).State);
        Assert.Equal(LinkCounterState.Captured, LinkCounterSample.Read(() => default).State);
    }

    private sealed class Statistics(Exception? failure = null, long firstCounter = 11) : IPInterfaceStatistics
    {
        public override long BytesReceived => throw new InvalidOperationException();
        public override long BytesSent => throw new InvalidOperationException();
        public override long IncomingPacketsWithErrors => failure is null ? firstCounter : throw failure;
        public override long OutgoingPacketsWithErrors => 12;
        public override long IncomingPacketsDiscarded => 13;
        public override long OutgoingPacketsDiscarded => 14;
        public override long IncomingUnknownProtocolPackets => throw new InvalidOperationException();
        public override long NonUnicastPacketsReceived => throw new InvalidOperationException();
        public override long NonUnicastPacketsSent => throw new InvalidOperationException();
        public override long OutputQueueLength => throw new InvalidOperationException();
        public override long UnicastPacketsReceived => throw new InvalidOperationException();
        public override long UnicastPacketsSent => throw new InvalidOperationException();
    }

    [Fact]
    public void LargestSingleInterfaceDeltasNeverSumVirtualPhysicalOverlaps()
    {
        var before = Snapshot(1, ("a", new(10,20,30,40)), ("b", new(100,200,300,400)));
        var after = Snapshot(5001, ("A", new(12,30,34,41)), ("b", new(105,203,320,407)));
        Assert.True(after.TryCompare(before, out var delta));
        Assert.Equal(new LinkCounters(5,10,20,7), delta);
        Assert.False(Snapshot(5001, ("a", new(9,30,34,41)), ("b", new(105,203,320,407))).TryCompare(before, out _));
        Assert.False(Snapshot(5001, ("a", new(12,30,34,41)), ("c", new(105,203,320,407))).TryCompare(before, out _));
        Assert.False(Snapshot(5001, ("a", new(12,30,34,41))).TryCompare(before, out _));
        Assert.False(Snapshot(10002, ("a", new(12,30,34,41)), ("b", new(105,203,320,407))).TryCompare(before, out _));
        Assert.False(Snapshot(11, ("a", new(12,30,34,41)), ("b", new(105,203,320,407))).TryCompare(before, out _));
        Assert.False(Snapshot(500, ("a", new(12,30,34,41)), ("b", new(105,203,320,407))).TryCompare(before, out _));
        Assert.True(Snapshot(5001, ("a", new(10,20,30,40)), ("b", new(100,200,300,400))).TryCompare(before, out var zero));
        Assert.Equal(default(LinkCounters), zero);
    }

    [Fact]
    public void CaptureRejectsDuplicateEmptyNegativeOversizedAndLongReadsAndCopiesIdentityRows()
    {
        Assert.Equal(NetworkRateTracker.MaxInterfaces, LinkCounterSample.MaximumInterfaces);
        Assert.Equal(LinkCounterState.Unavailable, Snapshot(1).State);
        Assert.Equal(LinkCounterState.Unknown, Snapshot(1, ("", default)).State);
        Assert.Equal(LinkCounterState.Unknown, Snapshot(1, ("a", default), ("A", default)).State);
        Assert.Equal(LinkCounterState.Unknown, Snapshot(1, ("a", new(0,0,-1,0))).State);
        Assert.Equal(LinkCounterState.Unknown, Snapshot(1, (new string('x', 513), default)).State);
        Assert.Equal(LinkCounterState.Unknown, Snapshot(1,
            Enumerable.Range(0,513).Select(i => (i.ToString(), default(LinkCounters))).ToArray()).State);
        Assert.Equal(LinkCounterState.Unknown, LinkCounterSample.Capture(new() { ["a"] = default }, 1, 1002, 1000).State);
        Assert.Equal(LinkCounterState.Unknown, LinkCounterSample.Capture(new() { ["a"] = default }, 1, 2, 0).State);
        var original = new Dictionary<string,LinkCounters> { ["a"] = new(1,1,1,1) };
        var snapshot = LinkCounterSample.Capture(original,1,11,1000);
        original["a"] = new(999,999,999,999);
        Assert.True(Snapshot(5001, ("a", new(2,2,2,2))).TryCompare(snapshot, out var delta));
        Assert.Equal(new LinkCounters(1,1,1,1),delta);
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        private readonly DateTimeOffset _epoch = new(2031, 2, 3, 4, 5, 0, TimeSpan.Zero);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public override DateTimeOffset GetUtcNow() => _epoch.AddTicks(_ticks);
        public Task Delay(TimeSpan by, CancellationToken token)
        { token.ThrowIfCancellationRequested(); _ticks += by.Ticks; return Task.CompletedTask; }
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    private static LinkCounterSample OwnedSnapshot(long at, params (string Key, LinkCounters Counters)[] rows)
    {
        var capture = new LinkCounterSample.OwnedCapture();
        foreach (var (key, counter) in rows) capture.Add(key, counter);
        return capture.Complete(at, at + 10, 1000);
    }

    [Fact]
    public void OwnedCaptureTransfersOnceAndCannotMutateAcceptedRows()
    {
        var capture = new LinkCounterSample.OwnedCapture();
        capture.Add("a", new(1,1,1,1));
        var accepted = capture.Complete(1, 11, 1000);
        Assert.Equal(LinkCounterState.Captured, accepted.State);
        capture.Add("a",new(999,999,999,999));
        capture.Add("b",default);
        Assert.Same(LinkCounterSample.Unknown, capture.Complete(1,11,1000));
        Assert.True(OwnedSnapshot(5001,("A",new(2,2,2,2))).TryCompare(accepted,out var delta));
        Assert.Equal(new LinkCounters(1,1,1,1),delta);
        Assert.Equal(LinkCounterState.Unavailable,OwnedSnapshot(1).State);
        foreach (var rows in new (string, LinkCounters)[][]
        {
            [("",default)], [("a",default),("A",default)], [("a",new(0,0,-1,0))],
            [(new string('x',513),default)],
            Enumerable.Range(0,513).Select(i => (i.ToString(),default(LinkCounters))).ToArray()
        })
            Assert.Same(LinkCounterSample.Unknown, OwnedSnapshot(1,rows));
        var invalid = new LinkCounterSample.OwnedCapture();
        invalid.Add("a",default);
        Assert.Same(LinkCounterSample.Unknown, invalid.Complete(1,1002,1000));
    }

    [Fact]
    public void RateTrackerRejectsWholeTopologyChangeEvenWhenEarlierRowsMatchAndRefreshesBaseline()
    {
        var tracker = new NetworkRateTracker();
        var gap = TimeSpan.FromSeconds(10);
        Dictionary<string,InterfaceBytes> Rows(params (string key,long rx,long tx)[] rows) =>
            rows.ToDictionary(x=>x.key,x=>new InterfaceBytes(x.rx,x.tx),StringComparer.OrdinalIgnoreCase);
        _ = tracker.Observe(Rows(("a",100,100),("b",500,500)),1,1000,gap);
        var changed = tracker.Observe(Rows(("A",150,200),("c",1000,1000)),5001,1000,gap);
        Assert.Equal((MetricReading.Unknown,MetricReading.Unknown),changed);
        var next = tracker.Observe(Rows(("a",200,250),("C",1050,1050)),10001,1000,gap);
        Assert.Equal((MetricReading.Valid(20),MetricReading.Valid(20)),next);
        var reset = tracker.Observe(Rows(("a",1,300),("c",1100,1100)),15001,1000,gap);
        Assert.Equal((MetricReading.Unknown,MetricReading.Valid(20)),reset);
    }

    [Fact]
    public void OwnedPassiveProjectionAvoidsDuplicateRowsAndPerInterfaceDelegateAllocation()
    {
        // Controlled comparison of the exact old and new managed projection paths.
        // Same statistics object, same interface keys and 60 adjacent accepted slots;
        // no real network traffic or Windows provider; no timing/FPS assertion.
        var ids = Enumerable.Range(0,16).Select(i => $"synthetic-{i}").ToArray();
        var stats = new Statistics();
        LinkCounterSlotSummary Run(bool owned)
        {
            var accumulator = new LinkCounterAccumulator();
            for (int i=0;i<60;i++)
            {
                LinkCounterSample captured;
                if (owned)
                {
                    var builder = new LinkCounterSample.OwnedCapture();
                    foreach (var id in ids)
                    {
                        var read = LinkCounterSample.Read(stats);
                        builder.Add(id,read.Counters);
                    }
                    captured = builder.Complete(i*5000L+1,i*5000L+11,1000);
                }
                else
                {
                    var rows = new Dictionary<string,LinkCounters>(StringComparer.OrdinalIgnoreCase);
                    foreach (var id in ids)
                    {
                        // Original live code: per-adapter capturing delegate then copied rows.
                        var source = stats;
                        var read = LinkCounterSample.Read(() => new(source.IncomingPacketsWithErrors,
                            source.OutgoingPacketsWithErrors,source.IncomingPacketsDiscarded,source.OutgoingPacketsDiscarded));
                        rows.Add(id,read.Counters);
                    }
                    captured = LinkCounterSample.Capture(rows,i*5000L+1,i*5000L+11,1000);
                }
                accumulator.Record(i,captured);
            }
            return accumulator.Snapshot()!;
        }
        var baseline = Run(false);
        var optimized = Run(true);
        Assert.Equal(baseline,optimized);
        Assert.Equal(60,optimized.CapturedSamples);
        Assert.Equal(59,optimized.ComparablePairs);
        long Measure(bool owned)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i=0;i<10;i++) _ = Run(owned);
            return GC.GetAllocatedBytesForCurrentThread()-before;
        }
        // Warm both JIT paths first; report actual bytes over 10 identical synthetic windows.
        long oldBytes = Measure(false), newBytes = Measure(true);
        Assert.True(newBytes < oldBytes*0.9, $"Old {oldBytes}; new {newBytes}");
        Console.WriteLine($"OWNED_LINK_PROJECTION_ALLOC_BYTES=old:{oldBytes};new:{newBytes};synthetic:true");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualRunnerUsesAdjacentAcceptedSlotsAndReportNeverExportsIdentifier(bool owned)
    {
        const string privateIdentity = "PRIVATE-NIC-IDENTIFIER";
        var clock = new ManualClock(); int calls = 0;
        var runner = new MonitoringRunner(clock, clock.Delay);
        var result = await runner.RunAsync(MonitoringDuration.Minutes5, () =>
        {
            int i = calls++;
            if (i == 2) return null;
            var sample = MonitoringSample.Unknown();
            sample.LinkCounters = i switch
            {
                4 => LinkCounterSample.Unavailable,
                5 => LinkCounterSample.Failed,
                6 => LinkCounterSample.Unknown,
                _ => owned ? OwnedSnapshot(i * 5000L + 1,(privateIdentity,new(i*2,i,i*3,i))) :
                    Snapshot(i * 5000L + 1,(privateIdentity,new(i*2,i,i*3,i)))
            };
            return Task.FromResult(sample);
        },null,default);
        var assessment = LinkCounterEvidence.Assess(result);
        var c = Assert.IsType<LinkCounterSlotSummary>(assessment.Counts);
        Assert.Equal(LinkCounterCoverage.Partial, assessment.Coverage);
        Assert.True(assessment.ExactTimingLedgerConsistent);
        Assert.Equal(59, result.AttemptedSamples);
        Assert.Equal(56,c.CapturedSamples);
        Assert.Equal(1,c.UnknownSamples); Assert.Equal(1,c.UnavailableSamples); Assert.Equal(1,c.FailedSamples);
        Assert.Equal(53,c.ComparablePairs);
        Assert.Equal(53,c.ErrorIncreasePairs); Assert.Equal(53,c.DiscardIncreasePairs);
        Assert.Equal(2L,c.LargestInErrors); Assert.Equal(3L,c.LargestInDiscards);
        var html = MonitoringHtmlReport.Build(result);
        Assert.Contains("LinkBrain: локальные интерфейсы",html);
        Assert.Contains("53",html);
        Assert.DoesNotContain(privateIdentity,html);
        Assert.DoesNotContain(privateIdentity,System.Text.Json.JsonSerializer.Serialize(result));
    }

    [Fact]
    public async Task LateReadDoesNotBecomeHiddenComparisonBaseline()
    {
        var clock = new ManualClock(); int calls = 0;
        var runner = new MonitoringRunner(clock,clock.Delay,(task,_,_) =>
        { if (calls == 2) clock.Advance(TimeSpan.FromSeconds(4.5)); return task; });
        var result = await runner.RunAsync(MonitoringDuration.Minutes5, () =>
        {
            int i = calls++;
            var sample = MonitoringSample.Unknown();
            sample.LinkCounters = Snapshot(i*5000L+1,("a",new(i,i,i,i)));
            return Task.FromResult(sample);
        },null,default);
        var c = Assert.IsType<LinkCounterSlotSummary>(result.LinkCounters);
        Assert.Equal(59,c.CapturedSamples); Assert.Equal(1,c.UnknownSamples);
        Assert.Equal(57,c.ComparablePairs);
        Assert.Equal(1L,c.LargestInErrors); // never bridges a failed read
    }

    [Fact]
    public async Task PopulatedExactFailedProbeIsUnknownAndCannotBridgeAdjacentPairs()
    {
        var clock = new ManualClock(); var domain = new MonitoringReadDomain(clock); int calls = 0;
        var runner = new MonitoringRunner(clock,clock.Delay,readDomain:domain);
        var result = await runner.RunAsync(MonitoringDuration.Minutes5, () =>
        {
            int i = calls++;
            var sample = MonitoringSample.Unknown();
            sample.LinkCounters = Snapshot(i*5000L+1,("a",new(i,i,i,i)));
            var task = Task.FromResult(sample);
            var stamp = new MonitoringTaskTiming(domain);
            stamp.Complete(clock.GetTimestamp(),clock.GetTimestamp(),probeReturned:i!=1);
            stamp.Attach(task);
            return task;
        },null,default);
        var exact = Assert.IsType<MonitoringTimingLedger>(MonitoringTimingLedger.ForExactResult(result));
        Assert.Equal(MonitoringSlotState.Failed,exact.Slots[1].State);
        var assessment = LinkCounterEvidence.Assess(result);
        var c = Assert.IsType<LinkCounterSlotSummary>(assessment.Counts);
        Assert.True(assessment.ExactTimingLedgerConsistent);
        Assert.Equal(59,c.CapturedSamples); Assert.Equal(1,c.UnknownSamples);
        Assert.Equal(57,c.ComparablePairs); Assert.Equal(1L,c.LargestInErrors);
    }

    [Fact]
    public async Task ExactLedgerRejectsCapturedOrAdjacentPairMismatchButCloneOnlyHasStructuralEvidence()
    {
        var clock = new ManualClock(); var domain = new MonitoringReadDomain(clock);
        var result = await new MonitoringRunner(clock,clock.Delay).RunAsync(MonitoringDuration.Minutes5,
            () => Task.FromResult(MonitoringSample.Unknown()),null,default);
        var counts = new LinkCounterSlotSummary(2,58,0,0,1,1,1,1,1,1,1);
        var clone = result with { LinkCounters=counts };
        var shape = LinkCounterEvidence.Assess(clone);
        Assert.Equal(LinkCounterCoverage.Partial,shape.Coverage);
        Assert.False(shape.ExactTimingLedgerConsistent);
        Assert.Contains(LinkCounterEvidence.DetailLines(shape),line=>line.Contains("только структура"));
        MonitoringTimingLedger Ledger()
        {
            var builder=new MonitoringTimingLedger.Builder(domain,0,60);
            for (int i=0;i<60;i++)
            {
                long tick=5L*i*domain.Clock.TimestampFrequency;
                builder.Attempt(i,tick,tick,null,i is 0 or 2 ? MonitoringSlotState.Completed : MonitoringSlotState.Failed,
                    MonitoringSample.Unknown());
            }
            return Assert.IsType<MonitoringTimingLedger>(builder.Seal(300*domain.Clock.TimestampFrequency,60,0,false));
        }
        Assert.True(MonitoringTimingLedger.Attach(clone,Ledger()));
        Assert.Equal(LinkCounterCoverage.Invalid,LinkCounterEvidence.Assess(clone).Coverage);
        var excess=result with { LinkCounters=new LinkCounterSlotSummary(3,57,0,0,0,0,0,null,null,null,null) };
        Assert.True(MonitoringTimingLedger.Attach(excess,Ledger()));
        Assert.Equal(LinkCounterCoverage.Invalid,LinkCounterEvidence.Assess(excess).Coverage);
    }

    [Fact]
    public async Task NoOptionalSourcePreservesLegacyOutputAndNoComparablePairIsUnknown()
    {
        var clock = new ManualClock();
        var result = await new MonitoringRunner(clock,clock.Delay).RunAsync(MonitoringDuration.Minutes5,
            () => Task.FromResult(MonitoringSample.Unknown()),null,default);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel(); bool read = false;
        var stopped = await new MonitoringRunner(clock,clock.Delay).RunAsync(MonitoringDuration.Minutes5,
            () => { read = true; return Task.FromResult(MonitoringSample.Unknown()); },null,cancelled.Token);
        Assert.True(stopped.Cancelled); Assert.False(read); Assert.Null(stopped.LinkCounters);
        Assert.Null(result.LinkCounters);
        Assert.Equal(LinkCounterCoverage.NotRecorded,LinkCounterEvidence.Assess(result).Coverage);
        Assert.DoesNotContain("LinkBrain: локальные интерфейсы",MonitoringHtmlReport.Build(result));
        var one = new LinkCounterSlotSummary(1,59,0,0,0,0,0,null,null,null,null);
        Assert.Equal(LinkCounterCoverage.Partial,LinkCounterEvidence.Assess(result with { LinkCounters=one }).Coverage);
        Assert.Contains(LinkCounterEvidence.DetailLines(LinkCounterEvidence.Assess(result with { LinkCounters=one })),
            s=>s.Contains("неизвестны, а не равны нулю"));
        Assert.Equal(LinkCounterCoverage.Invalid, LinkCounterEvidence.Assess(result with
        { LinkCounters=one with { LargestInErrors=0 } }).Coverage);
        Assert.Equal(LinkCounterCoverage.Invalid, LinkCounterEvidence.Assess(result with
        { LinkCounters=one with { ComparablePairs=1 } }).Coverage);
    }

    [Fact]
    public async Task ActualZeroOnlyAfterComparablePairAndForgedTotalsRejected()
    {
        var clock = new ManualClock(); int calls = 0;
        var result = await new MonitoringRunner(clock, clock.Delay).RunAsync(MonitoringDuration.Minutes5, () =>
        {
            var sample = MonitoringSample.Unknown();
            sample.LinkCounters = Snapshot(calls++*5000L+1,("local",default));
            return Task.FromResult(sample);
        },null,default);
        var assessed=LinkCounterEvidence.Assess(result);
        Assert.Equal(LinkCounterCoverage.Complete,assessed.Coverage);
        Assert.True(assessed.ExactTimingLedgerConsistent);
        var c=Assert.IsType<LinkCounterSlotSummary>(assessed.Counts);
        Assert.Equal(59,c.ComparablePairs);
        Assert.Equal(0L,c.LargestInErrors);
        Assert.Equal(0,c.ErrorIncreasePairs);
        Assert.Equal(LinkCounterCoverage.Invalid,LinkCounterEvidence.Assess(result with
        { LinkCounters=c with { ErrorIncreasePairs=1 } }).Coverage);
        Assert.Equal(LinkCounterCoverage.Invalid,LinkCounterEvidence.Assess(result with
        { LinkCounters=c with { CapturedSamples=59 } }).Coverage);
        Assert.Equal(LinkCounterCoverage.Invalid,LinkCounterEvidence.Assess(result with
        { LinkCounters=c with { LargestOutErrors=-1 } }).Coverage);
    }
}
