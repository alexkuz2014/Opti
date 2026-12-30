using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class PassiveMemoryReserveTests
{
    private sealed class Clock : TimeProvider
    {
        public long Ticks, WallOffset;
        public bool FailClock;
        public long Frequency = TimeSpan.TicksPerSecond;
        public override long TimestampFrequency => Frequency;
        public override long GetTimestamp() => FailClock ? throw new InvalidOperationException("synthetic clock") : Ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddDays(20000).AddTicks(Ticks + WallOffset);
        public PassiveMemoryReserveReceipt Minute(PassiveMemoryReserve r, long sequence, PassiveMemoryPoll? poll, int covered=12)
        {
            long start = Ticks; Ticks += TimeSpan.FromMinutes(1).Ticks;
            return r.Observe(sequence, start, Ticks, Enumerable.Range(0, 12).Select(i => i < covered ? poll : null).ToArray());
        }
    }
    private static readonly PassiveMemoryPoll Physical = new(95, 55, 20, 10, 30);
    private static readonly PassiveMemoryPoll Commit = new(55, 97, 0, 0, null);
    private static readonly PassiveMemoryPoll Io = new(50, 60, 0, 20, 30);
    private static readonly PassiveMemoryPoll Calm = new(40, 50, 0, 0, null);

    [Fact]
    public void RepeatedPhysicalPressureDropsOnlyOwnCopiesAndSuppressesUntilThreeCalmMinutes()
    {
        var c = new Clock(); var r = new PassiveMemoryReserve(c);
        byte[] source = [1,2,3]; Assert.True(r.TryStoreDerived(PassiveMemoryCacheKey.DerivedChart, source));
        source[0] = 9; Span<byte> output = stackalloc byte[3];
        Assert.True(r.TryCopyDerived(PassiveMemoryCacheKey.DerivedChart, output, out int n));
        Assert.Equal(3, n); Assert.Equal(1, output[0]);
        Assert.Equal(0, c.Minute(r, 1, Physical).DroppedCachePayloadBytes);
        var receipt = c.Minute(r, 2, Physical);
        Assert.Equal(PassiveMemoryPressure.PhysicalRead, receipt.RepeatedPressure);
        Assert.Equal(3, receipt.DroppedCachePayloadBytes); Assert.Equal(0, receipt.CachePayloadBytes);
        Assert.True(receipt.OptionalDiskWorkDeferred); Assert.True(receipt.SuppressedCache);
        Assert.False(receipt.CanClaimSystemMemoryReduction); Assert.False(receipt.CanClaimGameBenefit); Assert.False(receipt.CanModifyForeignApp);
        Assert.False(r.TryStoreDerived(PassiveMemoryCacheKey.DerivedChart, source));
        Assert.False(r.TryCopyDerived(PassiveMemoryCacheKey.DerivedChart, output, out _));
        Assert.Equal(9, source[0]);
        Assert.Equal(0, c.Minute(r, 3, Physical).DroppedCachePayloadBytes);
        Assert.True(c.Minute(r, 4, Calm).SuppressedCache); Assert.True(c.Minute(r, 5, Calm).SuppressedCache);
        Assert.False(c.Minute(r, 6, Calm).SuppressedCache);
        Assert.True(r.TryStoreDerived(PassiveMemoryCacheKey.DerivedChart, source));
    }

    [Fact]
    public void CommitAndIoOnlyAreDistinctAndIoDoesNotDropCache()
    {
        var c = new Clock(); var r = new PassiveMemoryReserve(c);
        Assert.True(r.TryStoreDerived(PassiveMemoryCacheKey.DerivedPreview, [1,2]));
        c.Minute(r, 1, Io); var io = c.Minute(r, 2, Io);
        Assert.Equal(PassiveMemoryPressure.IoOnly, io.RepeatedPressure); Assert.True(io.OptionalDiskWorkDeferred);
        Assert.Equal(0, io.DroppedCachePayloadBytes); Assert.Equal(2, io.CachePayloadBytes); Assert.False(io.SuppressedCache);
        c.Minute(r, 3, Commit); var commit = c.Minute(r, 4, Commit);
        Assert.Equal(PassiveMemoryPressure.Commit, commit.RepeatedPressure); Assert.Equal(2, commit.DroppedCachePayloadBytes);
    }

    [Fact]
    public void MissingReplayGapAndStaleMinuteCannotCreateOrResumeOpportunity()
    {
        var c = new Clock(); var r = new PassiveMemoryReserve(c);
        r.TryStoreDerived(PassiveMemoryCacheKey.DerivedSummary, [1]);
        c.Minute(r, 1, Physical); Assert.False(c.Minute(r, 2, Physical, 9).SufficientCoverage);
        Assert.Equal(0, c.Minute(r, 3, Physical).DroppedCachePayloadBytes);
        Assert.Equal(0, c.Minute(r, 5, Physical).DroppedCachePayloadBytes);
        Assert.Equal(0, c.Minute(r, 5, Physical).DroppedCachePayloadBytes);
        Assert.Equal(0, c.Minute(r, 6, Physical).DroppedCachePayloadBytes);
        Assert.Equal(1, c.Minute(r, 7, Physical).DroppedCachePayloadBytes);
        c.Minute(r, 8, Calm); c.Minute(r, 9, Calm);
        Assert.True(c.Minute(r, 10, null).SuppressedCache);
        Assert.True(c.Minute(r, 11, Calm).SuppressedCache);
        var now = c.Ticks; var past = Enumerable.Repeat<PassiveMemoryPoll?>(Calm, 12).ToArray();
        Assert.False(r.Observe(12, now-TimeSpan.FromMinutes(2).Ticks, now-TimeSpan.FromMinutes(1).Ticks, past).SufficientCoverage);
        Assert.True(c.Minute(r, 12, Calm).SuppressedCache);
    }

    [Fact]
    public void ThresholdsUseSamePollAndNeverInventUnknownOrMemoryFromSharedWorkingSet()
    {
        var samples = Enumerable.Range(0, 12).Select(i => i < 6 ? new PassiveMemoryPoll(95, 50, 0, 0, null) : new PassiveMemoryPoll(40, 50, 10, 10, 40)).ToArray();
        var m = PassiveMemoryReserve.Assess(samples);
        Assert.Equal(12, m.CoveredSlots); Assert.Equal(0, m.PhysicalReadSlots); Assert.Equal(0, m.IoOnlySlots);
        Assert.Equal(0, PassiveMemoryReserve.Assess(Enumerable.Repeat<PassiveMemoryPoll?>(new(95, 95, 10, 10, null), 12).ToArray()).CoveredSlots);
        Assert.Equal(0, PassiveMemoryReserve.Assess(Enumerable.Repeat<PassiveMemoryPoll?>(new(double.NaN, 95, 10, 10, 20), 12).ToArray()).CoveredSlots);
        Assert.Equal(0, PassiveMemoryReserve.Assess([Physical]).CoveredSlots);
    }

    [Fact]
    public void BoundedOwnCacheHasNoForeignHandleOrUnboundedKey()
    {
        var r = new PassiveMemoryReserve(new Clock()); byte[] payload = new byte[PassiveMemoryReserve.MaxEntryBytes];
        foreach (var k in Enum.GetValues<PassiveMemoryCacheKey>()) Assert.True(r.TryStoreDerived(k, payload));
        Assert.False(r.TryStoreDerived((PassiveMemoryCacheKey)999, payload));
        Assert.False(r.TryStoreDerived(PassiveMemoryCacheKey.DerivedChart, new byte[PassiveMemoryReserve.MaxEntryBytes+1]));
        Assert.True(r.TryStoreDerived(PassiveMemoryCacheKey.DerivedChart, [4]));
        Assert.False(r.TryCopyDerived(PassiveMemoryCacheKey.DerivedChart, [], out _));
    }
    [Fact]
    public void ChromeRouteOffersFixedOfficialHelpOnlyAfterEvidenceAndExplicitConsent()
    {
        var c = new Clock(); var r = new PassiveMemoryReserve(c);
        var scope = new object(); const long GiB = 1L << 30;
        PassiveMemoryChromeObservation Read() => new(scope, c.GetUtcNow(), c.GetTimestamp(), c.TimestampFrequency, 3*GiB, 4*GiB, GiB, 2*GiB, 10, 10, true, true);
        var once = c.Minute(r, 1, Physical); var review = new PassiveMemoryChromeReview(c);
        Assert.False(review.Offer(once, Read()));
        var pressure = c.Minute(r, 2, Physical);
        Assert.False(review.Offer(pressure, Read() with { ExactChromeIdentity = false }));
        Assert.False(review.Offer(pressure, Read() with { CoveredProcesses = 1 }));
        Assert.False(review.Offer(pressure, Read() with { PrivateResidentBytes = GiB }));
        Assert.True(review.Offer(pressure, Read())); Assert.Null(review.GrantHelpLink(false));
        Assert.Null(review.GrantHelpLink(true)); Assert.Equal(PassiveMemoryChromeState.Declined, review.State);
        var approved = new PassiveMemoryChromeReview(c); Assert.True(approved.Offer(pressure, Read()));
        Assert.Equal(PassiveMemoryChromeReview.OfficialHelp, approved.GrantHelpLink(true));
        Assert.Null(approved.GrantHelpLink(true));
        c.Ticks += TimeSpan.FromSeconds(30).Ticks;
        var measured = approved.ObserveAfter(true, Read() with { PrivateResidentBytes = 2*GiB, PhysicalAvailableBytes = 2*GiB });
        Assert.Equal(PassiveMemoryChromeState.ObservedComparison, measured.State);
        Assert.Equal(-GiB, measured.PrivateResidentDelta); Assert.Equal(GiB, measured.PhysicalAvailableDelta);
        Assert.False(measured.SettingReadbackVerified); Assert.False(measured.CanClaimCausalBenefit); Assert.False(measured.CanModifyForeignApp);
        Assert.Equal(PassiveMemoryChromeState.ReadbackUnknown, approved.ObserveAfter(true, Read()).State);
    }

    [Fact]
    public void ChromeUnknownOrUnapprovedAfterNeverClaimsSettingReadback()
    {
        var c = new Clock(); var reserve = new PassiveMemoryReserve(c); c.Minute(reserve, 1, Commit);
        var pressure = c.Minute(reserve, 2, Commit); var scope = new object(); const long GiB = 1L<<30;
        PassiveMemoryChromeObservation Read() => new(scope, c.GetUtcNow(), c.GetTimestamp(), c.TimestampFrequency, GiB, 3*GiB, GiB, GiB, 10, 10, true, true);
        foreach (var fault in new[] {0,1,2,3})
        {
            var review = new PassiveMemoryChromeReview(c); Assert.True(review.Offer(pressure, Read()));
            Assert.NotNull(review.GrantHelpLink(true)); c.Ticks += TimeSpan.FromSeconds(2).Ticks;
            var after = fault switch {1 => Read() with { Scope = new object() }, 2 => Read() with { ComparableActiveWorkload = false }, 3 => Read() with { CoveredProcesses = 1 }, _ => Read()};
            var result = review.ObserveAfter(fault != 0, after);
            Assert.Equal(PassiveMemoryChromeState.ReadbackUnknown, result.State); Assert.Null(result.PrivateCommitDelta);
        }
    }

    [Fact]
    public void ClockRegressionAndStaleGrantAreTerminalEvenIfWallClockReturns()
    {
        var c = new Clock(); var r = new PassiveMemoryReserve(c); c.Minute(r, 1, Physical);
        var pressure = c.Minute(r, 2, Physical); var scope = new object(); const long GiB = 1L << 30;
        PassiveMemoryChromeObservation Read() => new(scope, c.GetUtcNow(), c.GetTimestamp(), c.TimestampFrequency, 3*GiB, 4*GiB, GiB, GiB, 10, 10, true, true);
        var stale = new PassiveMemoryChromeReview(c); Assert.True(stale.Offer(pressure, Read()));
        c.Ticks += TimeSpan.FromMinutes(2).Ticks; c.WallOffset = -TimeSpan.FromMinutes(2).Ticks;
        Assert.Null(stale.GrantHelpLink(true)); Assert.Equal(PassiveMemoryChromeState.ReadbackUnknown, stale.State);
        c.WallOffset = 0; Assert.Null(stale.GrantHelpLink(true)); Assert.False(stale.Offer(pressure, Read()));
        Assert.False(new PassiveMemoryChromeReview(c).Offer(pressure, Read()));
        c.Minute(r, 3, Physical); pressure = c.Minute(r, 4, Physical);
        var back = new PassiveMemoryChromeReview(c); Assert.True(back.Offer(pressure, Read()));
        c.Ticks -= TimeSpan.FromSeconds(1).Ticks;
        Assert.Null(back.GrantHelpLink(true)); Assert.Equal(PassiveMemoryChromeState.ReadbackUnknown, back.State);
        c.Ticks += TimeSpan.FromSeconds(1).Ticks;
        var after = new PassiveMemoryChromeReview(c); Assert.True(after.Offer(pressure, Read())); Assert.NotNull(after.GrantHelpLink(true));
        c.Ticks += TimeSpan.FromMinutes(11).Ticks; c.WallOffset = -TimeSpan.FromMinutes(10).Ticks;
        Assert.Equal(PassiveMemoryChromeState.ReadbackUnknown, after.ObserveAfter(true, Read()).State);
    }

    [Fact]
    public void NullBadClockAndMalformedEvidenceCannotResumeOrAuthorize()
    {
        var c = new Clock(); var reserve = new PassiveMemoryReserve(c); reserve.TryStoreDerived(PassiveMemoryCacheKey.DerivedSummary,[1]);
        c.Minute(reserve,1,Physical); var pressure=c.Minute(reserve,2,Physical);
        Assert.True(pressure.SuppressedCache);
        Assert.Equal(0, PassiveMemoryReserve.Assess(null).CoveredSlots);
        var review=new PassiveMemoryChromeReview(c);
        var scope=new object(); const long GiB=1L<<30;
        var before=new PassiveMemoryChromeObservation(scope,c.GetUtcNow(),c.GetTimestamp(),c.TimestampFrequency,3*GiB,4*GiB,GiB,GiB,10,10,true,true);
        Assert.False(review.Offer(null,before)); Assert.False(review.Offer(pressure,null));
        Assert.False(review.Offer(pressure with { RepeatedPressure=(PassiveMemoryPressure)255 },before));
        Assert.False(review.Offer(pressure with { OwnerClock=new Clock() },before));
        c.FailClock=true;
        Assert.False(review.Offer(pressure,before));
        Assert.True(reserve.Observe(3,0,0,null).SuppressedCache);
        c.FailClock=false;
        Assert.True(review.Offer(pressure,before)); c.FailClock=true;
        Assert.Null(review.GrantHelpLink(true)); Assert.Equal(PassiveMemoryChromeState.ReadbackUnknown,review.State);
        c.FailClock=false; Assert.Null(review.GrantHelpLink(true));
    }

    [Fact]
    public void ChangedClockFrequencyNeverReinterpretsOldMinuteOrChromeReceipt()
    {
        var c=new Clock(); var reserve=new PassiveMemoryReserve(c); reserve.TryStoreDerived(PassiveMemoryCacheKey.DerivedSummary,[1]);
        c.Minute(reserve,1,Physical); var pressure=c.Minute(reserve,2,Physical);
        Assert.True(pressure.SuppressedCache); Assert.Equal(c.Frequency,pressure.OwnerTimestampFrequency);
        var scope=new object(); const long GiB=1L<<30;
        PassiveMemoryChromeObservation Read() => new(scope,c.GetUtcNow(),c.GetTimestamp(),c.TimestampFrequency,3*GiB,4*GiB,GiB,GiB,10,10,true,true);
        var offered=new PassiveMemoryChromeReview(c); Assert.True(offered.Offer(pressure,Read()));
        var granted=new PassiveMemoryChromeReview(c); Assert.True(granted.Offer(pressure,Read())); Assert.NotNull(granted.GrantHelpLink(true));
        c.Frequency*=2;
        Assert.False(new PassiveMemoryChromeReview(c).Offer(pressure,Read()));
        Assert.Null(offered.GrantHelpLink(true)); Assert.Equal(PassiveMemoryChromeState.ReadbackUnknown,offered.State);
        c.Ticks+=TimeSpan.FromSeconds(1).Ticks;
        Assert.Equal(PassiveMemoryChromeState.ReadbackUnknown,granted.ObserveAfter(true,Read()).State);
        Assert.False(c.Minute(reserve,3,Calm).SufficientCoverage);
        c.Frequency=TimeSpan.TicksPerSecond;
        Assert.True(c.Minute(reserve,4,Calm).SuppressedCache); Assert.False(c.Minute(reserve,5,Calm).SufficientCoverage);
        Assert.True(c.Minute(reserve,6,Calm).SuppressedCache); Assert.Null(offered.GrantHelpLink(true));
    }

}
