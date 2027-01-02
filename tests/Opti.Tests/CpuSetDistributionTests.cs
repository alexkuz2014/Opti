using Opti.Workflow.Game;
using System.Buffers.Binary;
using System.Collections.Immutable;
using Opti.Native;
using Opti.Workflow.Resources;

namespace Opti.Tests;

public sealed class CpuSetDistributionTests
{
    private static readonly CpuSetProcessIdentity Browser = new(Environment.ProcessId == 4242 ? 4243 : 4242,
        133_000_000_000_000_000, 2, "verified-user", "verified-vendor-browser-image");

    private static byte[] Record(uint id, ushort group, byte logical, byte core, byte efficiency,
        CpuSetFlags flags = CpuSetFlags.None, int size = 32, byte cache = 0)
    {
        // Ordinary Windows record layouts; an older/varying buffer can end before a complete row.
        var row = new byte[size];
        BinaryPrimitives.WriteUInt32LittleEndian(row, (uint)size);
        BinaryPrimitives.WriteUInt32LittleEndian(row.AsSpan(8), id);
        BinaryPrimitives.WriteUInt16LittleEndian(row.AsSpan(12), group);
        row[14] = logical;
        row[15] = core;
        row[16] = cache;
        row[18] = efficiency;
        row[19] = (byte)flags;
        return row;
    }

    private static CpuSetTopology Hybrid(CpuSetFlags last = CpuSetFlags.None) => CpuSetTopologyNative.Decode(
        [.. Record(43, 0, 0, 0, 0), .. Record(41, 0, 1, 0, 0), .. Record(42, 0, 2, 1, 0),
         .. Record(51, 0, 3, 2, 7), .. Record(50, 0, 4, 3, 7, last)], [5])!;

    [Fact]
    public void ProcessControlEntryDefaultsToUnavailableAndLinuxCannotCreatePlacement()
    {
        IProcessControl nonNative = new NoProcessControl();
        var candidate = new BackgroundFocusProcess(BackgroundFocusApp.Paint, int.MaxValue, 123, 1, (nint)456);
        Assert.Null(nonNative.ListCpuSetCandidates());
        Assert.Null(nonNative.CreateCpuSetPlacement(candidate));
        if (!OperatingSystem.IsWindows())
        {
            IProcessControl native = new SystemProcessControl();
            Assert.Null(native.ListCpuSetCandidates());
            Assert.Null(native.CreateCpuSetPlacement(candidate));
        }
    }

    private sealed class NoProcessControl : IProcessControl
    {
        public IReadOnlyList<ProcInfo> List() => [];
    }

    [Fact]
    public void WindowsAdapterCannotOpenForeignSelectionOrFallBackOutsideWindows()
    {
        var selected = new BackgroundFocusProcess(BackgroundFocusApp.Paint, int.MaxValue, 123, 1, (nint)456);
        var platform = new WindowsCpuSetPlatform(selected);
        Assert.Null(platform.Open(platform.Identity with { CreatedAtFileTimeUtc = 124 }, forWrite: true));
        Assert.Null(platform.Open(platform.Identity with { ImageKey = "Discord" }, forWrite: true));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Null(platform.ReadTopology());
            Assert.Null(platform.Open(platform.Identity, forWrite: false));
            Assert.Null(platform.Open(platform.Identity, forWrite: true));
            using var lease = new CpuSetDistribution(platform);
            Assert.Equal(CpuSetStatus.TopologyUnavailable, lease.Review(platform.Identity).Status);
        }
    }

    [Fact]
    public void WindowsTopologyPreservesGroupsPhysicalIndicesAndReportedClasses()
    {
        var futureRecord = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(futureRecord, 16);
        BinaryPrimitives.WriteUInt32LittleEndian(futureRecord.AsSpan(4), 1);
        var t = Assert.IsType<CpuSetTopology>(CpuSetTopologyNative.Decode(
            [.. Record(400, 1, 1, 0, 9), .. futureRecord, .. Record(10, 0, 0, 0, 0, size: 40),
             .. Record(30, 0, 1, 0, 0), .. Record(330, 1, 0, 0, 9, CpuSetFlags.Allocated)], [2, 2]));
        Assert.Equal(4, t.LogicalProcessors);
        Assert.Equal(2, t.Cores);
        Assert.Equal(new ushort[] { 0, 1 }, t.Groups.Select(g => g.Group));
        Assert.Equal(new CpuSetClass(0, 2, 1, 2), Assert.Single(t.Groups[0].Classes));
        Assert.Equal(new CpuSetClass(9, 2, 1, 1), Assert.Single(t.Groups[1].Classes));
        Assert.Equal(new uint[] { 10, 30, 330, 400 }, t.Entries.Select(e => e.Id));
    }

    [Fact]
    public void CacheDomainsAreGroupRelativeAndCountWholePhysicalCores()
    {
        var t = Assert.IsType<CpuSetTopology>(CpuSetTopologyNative.Decode(
            [.. Record(1, 0, 0, 0, 0, cache: 3), .. Record(2, 0, 1, 0, 0, cache: 3),
             .. Record(3, 0, 2, 1, 0, CpuSetFlags.Parked, cache: 6),
             .. Record(4, 1, 0, 0, 0, cache: 3)], [3, 1]));
        Assert.Equal(new byte[] { 3, 3, 6, 3 }, t.Entries.Select(e => e.LastLevelCacheIndex));
        Assert.Equal(new CpuSetCacheDomain[] { new(3, 2, 1, 2), new(6, 1, 1, 0) }, t.Groups[0].CacheDomains);
        Assert.Equal(new CpuSetCacheDomain(3, 1, 1, 1), Assert.Single(t.Groups[1].CacheDomains));
        Assert.Null(CpuSetTopologyNative.Decode([.. Record(1, 0, 0, 0, 0, cache: 3),
            .. Record(2, 0, 1, 0, 0, cache: 6)], [2]));
    }

    [Fact]
    public void CacheDomainDriftAfterReviewNeverOpensWriterOrChangesExistingPolicy()
    {
        var platform = new Platform();
        using var session = new CpuSetDistribution(platform);
        var review = session.Review(Browser);
        Assert.Equal(CpuSetStatus.Ready, review.Status);
        // Same processor IDs, counts, classes and flags; only actual reported cache membership changed.
        platform.Topology = CpuSetTopologyNative.Decode(
            [.. Record(43, 0, 0, 0, 0), .. Record(41, 0, 1, 0, 0), .. Record(42, 0, 2, 1, 0),
             .. Record(51, 0, 3, 2, 7, cache: 1), .. Record(50, 0, 4, 3, 7)], [5]);
        Assert.NotNull(platform.Topology);
        Assert.Equal(CpuSetStatus.ReviewAgain, session.Apply(review, 7).Status);
        Assert.Equal(0, platform.WriterOpened);
        Assert.Empty(platform.Writes);
        // A fresh user-reviewed selection still uses the original eligibility and exact lease.
        var again = session.Review(Browser);
        Assert.Equal(CpuSetStatus.Ready, again.Status);
        Assert.Equal(CpuSetStatus.Applied, session.Apply(again, 7).Status);
        Assert.Equal(CpuSetStatus.Restored, session.Restore().Status);
    }

    [Fact]
    public void CacheDomainDriftAtFinalWriterReadRejectsBeforeNativeSetter()
    {
        var platform = new Platform();
        using var session = new CpuSetDistribution(platform);
        var review = session.Review(Browser);
        Assert.Equal(CpuSetStatus.Ready, review.Status);
        var changed = CpuSetTopologyNative.Decode(
            [.. Record(43, 0, 0, 0, 0), .. Record(41, 0, 1, 0, 0), .. Record(42, 0, 2, 1, 0),
             .. Record(51, 0, 3, 2, 7, cache: 1), .. Record(50, 0, 4, 3, 7)], [5]);
        Assert.NotNull(changed);
        var wanted = review.Choices.Single(c => c.EfficiencyClass == 7).Ids;
        Assert.True(ProcessPowerNative.MatchesReviewedCpuSetTopology(review.Topology, review.Topology, wanted));
        Assert.False(ProcessPowerNative.MatchesReviewedCpuSetTopology(changed, review.Topology, wanted));
        Assert.False(ProcessPowerNative.MatchesReviewedCpuSetTopology(review.Topology, null, wanted));
        Assert.False(ProcessPowerNative.MatchesReviewedCpuSetTopology(null, review.Topology, wanted));
        // The workflow's earlier review and apply read see the original topology. Change only
        // at writer acquisition, so the final native-edge predicate is what rejects the write.
        platform.OnWriterOpen = () => platform.Topology = changed;
        Assert.Equal(new CpuSetReceipt(CpuSetStatus.Unchanged, false), session.Apply(review, 7));
        Assert.Equal(1, platform.WriterOpened);
        Assert.Equal(2, platform.TopologyReads);
        Assert.Empty(platform.Writes);
        Assert.Empty(platform.State.DefaultSets);
        Assert.Equal(CpuSetStatus.ReviewAgain, session.Apply(review, 7).Status);
        // Explicit new review of the changed topology remains eligible; owned restore
        // uses the exact empty baseline rather than requiring topology to stay unchanged.
        platform.OnWriterOpen = null;
        var fresh = session.Review(Browser);
        Assert.Equal(CpuSetStatus.Applied, session.Apply(fresh, 7).Status);
        platform.Topology = Hybrid();
        Assert.Equal(CpuSetStatus.Restored, session.Restore().Status);
        Assert.Equal(2, platform.Writes.Count);
        Assert.Empty(platform.Writes[1]);
    }

    [Fact]
    public void IncompleteAmbiguousOrInconsistentTopologyIsUnknown()
    {
        byte[] one = Record(20, 0, 0, 0, 0);
        Assert.Null(CpuSetTopologyNative.Decode(one.AsSpan(0, one.Length - 1), [1]));
        Assert.Null(CpuSetTopologyNative.Decode(one, [2]));
        Assert.Null(CpuSetTopologyNative.Decode(one, [1, 1]));
        Assert.Null(CpuSetTopologyNative.Decode([.. one, .. Record(20, 0, 1, 1, 1)], [2]));
        Assert.Null(CpuSetTopologyNative.Decode([.. one, .. Record(21, 0, 0, 1, 1)], [2]));
        Assert.Null(CpuSetTopologyNative.Decode([.. one, .. Record(21, 0, 1, 0, 1)], [2]));
    }

    [Fact]
    public void MultipleGroupsAndUniformOrUnknownTopologyAreNotWritable()
    {
        var platform = new Platform
        {
            Topology = CpuSetTopologyNative.Decode([.. Record(1, 0, 0, 0, 0), .. Record(2, 1, 0, 0, 1)], [1, 1]),
        };
        using var session = new CpuSetDistribution(platform);
        Assert.Equal(CpuSetStatus.UnsupportedTopology, session.Review(Browser).Status);
        platform.Topology = CpuSetTopologyNative.Decode(Record(1, 0, 0, 0, 0), [1]);
        Assert.Equal(CpuSetStatus.UnsupportedTopology, session.Review(Browser).Status);
        platform.Topology = null;
        Assert.Equal(CpuSetStatus.TopologyUnavailable, session.Review(Browser).Status);
        Assert.Equal(0, platform.Opened);
        Assert.Empty(platform.Writes);
    }

    [Theory]
    [InlineData(CpuSetFlags.Parked)]
    [InlineData(CpuSetFlags.Allocated)]
    [InlineData(CpuSetFlags.Allocated | CpuSetFlags.AllocatedToTarget)]
    [InlineData(CpuSetFlags.Realtime)]
    [InlineData((CpuSetFlags)16)]
    public void UnknownOrUnavailableSetExcludesItsWholeClass(CpuSetFlags flags)
    {
        var platform = new Platform { Topology = Hybrid(flags) };
        using var session = new CpuSetDistribution(platform);
        var review = session.Review(Browser);
        Assert.Equal(CpuSetStatus.Ready, review.Status);
        Assert.Equal(0, Assert.Single(review.Choices).EfficiencyClass);
        Assert.Equal(1, review.Topology!.Groups[0].Classes[1].AvailableLogicalProcessors);
        Assert.Equal(CpuSetStatus.ReviewAgain, session.Apply(review, 7).Status);
        Assert.Empty(platform.Writes);
    }

    [Fact]
    public void TwoLogicalSiblingsDoNotCountAsTwoSeparateCores()
    {
        var platform = new Platform
        {
            Topology = CpuSetTopologyNative.Decode([.. Record(1, 0, 0, 0, 0), .. Record(2, 0, 1, 0, 0),
                .. Record(3, 0, 2, 1, 9), .. Record(4, 0, 3, 1, 9)], [4]),
        };
        using var session = new CpuSetDistribution(platform);
        Assert.Equal(CpuSetStatus.NoSafeChoice, session.Review(Browser).Status);
        Assert.Equal(0, platform.Opened);
    }

    [Fact]
    public void ExactReviewedChoiceAndOwnedUndoUseTheSameScope()
    {
        var platform = new Platform();
        using var session = new CpuSetDistribution(platform);
        var review = session.Review(Browser);
        Assert.Equal(CpuSetStatus.Ready, review.Status);
        Assert.Equal(new byte[] { 0, 7 }, review.Choices.Select(c => c.EfficiencyClass));
        Assert.Empty(platform.Writes);
        Assert.Equal(1, platform.Disposed); // read-only preview is not a retained write handle

        Assert.Equal(new CpuSetReceipt(CpuSetStatus.Applied, true), session.Apply(review, 0));
        Assert.Equal(new uint[] { 41, 42, 43 }, Assert.Single(platform.Writes).ToArray());
        Assert.Equal(CpuSetStatus.LeaseOutstanding, session.Apply(review, 7).Status);
        // The application can close its window or independently change other scheduling policy.
        platform.State = platform.State with { VerifiedWindow = false, OtherPolicy = CpuSetOtherPolicy.Explicit };
        Assert.Equal(new CpuSetReceipt(CpuSetStatus.Restored, false), session.Restore());
        Assert.Empty(platform.Writes[1]);
        Assert.Equal(2, platform.Opened);
        Assert.Equal(1, platform.WriterOpened);
        Assert.Equal(2, platform.Disposed);
        Assert.Equal(CpuSetStatus.NoLease, session.Restore().Status);
        Assert.Equal(2, platform.TopologyReads);
    }

    [Theory]
    [InlineData("nonempty", CpuSetStatus.ExistingPolicy)]
    [InlineData("hard-mask", CpuSetStatus.ExistingPolicy)]
    [InlineData("job-or-qos", CpuSetStatus.ExistingPolicy)]
    [InlineData("unknown-policy", CpuSetStatus.Unverified)]
    [InlineData("unknown-defaults", CpuSetStatus.Unverified)]
    [InlineData("foreign-owner", CpuSetStatus.Ineligible)]
    [InlineData("no-window", CpuSetStatus.Ineligible)]
    public void ExistingSchedulingPolicyAndUnprovenCustodyNeverOfferAWritableChoice(string why, CpuSetStatus status)
    {
        var platform = new Platform();
        platform.State = why switch
        {
            "nonempty" => platform.State with { DefaultSets = [51, 43] },
            "hard-mask" => platform.State with { Affinity = new(0, 0b1110, 0b11111) },
            "job-or-qos" => platform.State with { OtherPolicy = CpuSetOtherPolicy.Explicit },
            "unknown-policy" => platform.State with { OtherPolicy = CpuSetOtherPolicy.Unknown },
            "unknown-defaults" => platform.State with { DefaultSets = default },
            "foreign-owner" => platform.State with { State = CpuSetTargetState.Ineligible },
            "no-window" => platform.State with { VerifiedWindow = false },
            _ => throw new ArgumentOutOfRangeException(nameof(why)),
        };
        using var session = new CpuSetDistribution(platform);
        var review = session.Review(Browser);
        Assert.Equal(status, review.Status);
        Assert.Empty(review.Choices);
        Assert.Equal(CpuSetStatus.ReviewAgain, session.Apply(review, 0).Status);
        Assert.Equal(0, platform.WriterOpened);
        Assert.Empty(platform.Writes);
    }

    [Theory]
    [InlineData("policy", CpuSetStatus.ExistingPolicy)]
    [InlineData("prior-sets", CpuSetStatus.ExistingPolicy)]
    [InlineData("window", CpuSetStatus.Ineligible)]
    [InlineData("reused-pid", CpuSetStatus.Ineligible)]
    [InlineData("parked", CpuSetStatus.ReviewAgain)]
    public void OrdinaryChangesAfterReviewDoNotRebaseOrWrite(string changed, CpuSetStatus status)
    {
        var platform = new Platform();
        using var session = new CpuSetDistribution(platform);
        var review = session.Review(Browser);
        Assert.Equal(CpuSetStatus.Ready, review.Status);
        platform.State = changed switch
        {
            "policy" => platform.State with { OtherPolicy = CpuSetOtherPolicy.Explicit },
            "prior-sets" => platform.State with { DefaultSets = [41] },
            "window" => platform.State with { VerifiedWindow = false },
            "reused-pid" => platform.State with { Identity = Browser with { CreatedAtFileTimeUtc = Browser.CreatedAtFileTimeUtc + 100_000 } },
            _ => platform.State,
        };
        if (changed == "parked") platform.Topology = Hybrid(CpuSetFlags.Parked);
        Assert.Equal(status, session.Apply(review, 7).Status);
        Assert.Equal(CpuSetStatus.ReviewAgain, session.Apply(review, 7).Status);
        Assert.Empty(platform.Writes);
    }

    [Fact]
    public void CopiedOrReplacedApprovalsCannotApply()
    {
        var platform = new Platform();
        using var session = new CpuSetDistribution(platform);
        var first = session.Review(Browser);
        var second = session.Review(Browser);
        Assert.Equal(CpuSetStatus.ReviewAgain, session.Apply(first, 7).Status);
        Assert.Equal(CpuSetStatus.ReviewAgain, session.Apply(second, 7).Status);
        var third = session.Review(Browser);
        Assert.Equal(CpuSetStatus.ReviewAgain, session.Apply(third with { }, 7).Status);
        Assert.Equal(0, platform.WriterOpened);
    }

    [Fact]
    public void DisappearedProcessAndExternalSelectionNeverTriggerAReset()
    {
        var platform = new Platform();
        using var session = new CpuSetDistribution(platform);
        Assert.Equal(CpuSetStatus.Applied, session.Apply(session.Review(Browser), 7).Status);
        platform.State = platform.State with { DefaultSets = [43] };
        Assert.Equal(CpuSetStatus.OtherSelectionKept, session.Restore().Status);
        Assert.Single(platform.Writes);
        Assert.Equal(new uint[] { 43 }, platform.State.DefaultSets.ToArray());

        platform.State = platform.State with { DefaultSets = [] };
        Assert.Equal(CpuSetStatus.Applied, session.Apply(session.Review(Browser), 7).Status);
        platform.State = new(CpuSetTargetState.Exited);
        Assert.Equal(new CpuSetReceipt(CpuSetStatus.ProcessExited, false), session.EndSession());
        Assert.Equal(2, platform.Writes.Count);
        Assert.Equal(4, platform.Opened);
        Assert.Equal(4, platform.Disposed);
        Assert.Equal(CpuSetStatus.Closed, session.Review(Browser).Status);
    }

    [Fact]
    public void AcceptedWriteWithUnreadableResultRemainsUnverifiedAndCanBeRestoredOnlyAfterExactRead()
    {
        var platform = new Platform();
        platform.Write = ids =>
        {
            platform.State = platform.State with { DefaultSets = ids };
            if (!ids.IsEmpty) platform.DenyRead = true;
            return true;
        };
        using var session = new CpuSetDistribution(platform);
        Assert.Equal(new CpuSetReceipt(CpuSetStatus.Unverified, true), session.Apply(session.Review(Browser), 7));
        Assert.Equal(new CpuSetReceipt(CpuSetStatus.Unverified, true), session.Restore());
        Assert.Single(platform.Writes);
        platform.DenyRead = false;
        Assert.Equal(new CpuSetReceipt(CpuSetStatus.Restored, false), session.Restore());
        Assert.Equal(2, platform.Writes.Count);
    }

    [Fact]
    public void FailedWriteCannotClaimOwnershipOfMatchingExternalSets()
    {
        var platform = new Platform();
        using var session = new CpuSetDistribution(platform);
        platform.Write = ids => { platform.State = platform.State with { DefaultSets = ids }; return false; };
        Assert.Equal(new CpuSetReceipt(CpuSetStatus.Unverified, true), session.Apply(session.Review(Browser), 7));
        Assert.Equal(new CpuSetReceipt(CpuSetStatus.OtherSelectionKept, false), session.Restore());
        Assert.Single(platform.Writes);
        Assert.Equal(new uint[] { 50, 51 }, platform.State.DefaultSets.ToArray());
    }

    [Fact]
    public void RestoreRequiresExactReadbackAndNeverRetriesOrReopensTheProcessOnItsOwn()
    {
        var platform = new Platform();
        using var session = new CpuSetDistribution(platform);
        Assert.Equal(CpuSetStatus.Applied, session.Apply(session.Review(Browser), 7).Status);
        platform.Write = _ => true; // platform reported success, but selection didn't change
        Assert.Equal(new CpuSetReceipt(CpuSetStatus.Unverified, true), session.Restore());
        Assert.Equal(2, platform.Writes.Count);
        Assert.Equal(2, platform.Opened);
        platform.DenyRead = true;
        Assert.Equal(new CpuSetReceipt(CpuSetStatus.Unverified, false), session.EndSession());
        Assert.Equal(2, platform.Writes.Count);
        Assert.Equal(2, platform.Opened);
        Assert.Equal(2, platform.Disposed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SameHandlePollingRestoresOnForegroundOrExpiry(bool foreground)
    {
        var platform = new Platform();
        var clock = new ManualClock();
        int releases = 0;
        using var session = new CpuSetDistribution(platform, Browser, clock, () => new Release(() => ++releases));
        Assert.Equal(CpuSetStatus.Applied, session.Apply(session.Review(), 7).Status);
        Assert.Equal(new CpuSetReceipt(CpuSetStatus.Active, true), session.Tick());
        Assert.Single(platform.Writes);
        if (foreground) platform.State = platform.State with { VerifiedWindow = false };
        else clock.Elapsed = CpuSetDistribution.Duration;
        Assert.Equal(new CpuSetReceipt(CpuSetStatus.Restored, false), session.Tick());
        Assert.Equal(1, releases);
        Assert.Equal(2, platform.Opened);
        Assert.Equal(2, platform.Writes.Count);
        Assert.Equal(CpuSetStatus.NoLease, session.Tick().Status);
    }

    [Fact]
    public void StaleReviewOrOtherActionCannotOpenWriteHandle()
    {
        var platform = new Platform();
        var clock = new ManualClock();
        using var session = new CpuSetDistribution(platform, Browser, clock, () => null);
        Assert.Equal(CpuSetStatus.ActionInUse, session.Apply(session.Review(), 7).Status);
        var review = session.Review();
        clock.Elapsed = TimeSpan.FromMinutes(2);
        Assert.Equal(CpuSetStatus.ReviewAgain, session.Apply(review, 7).Status);
        Assert.Equal(0, platform.WriterOpened);
    }

    [Fact]
    public void ExpiryPollDoesNotRetryAnUnconfirmedRollbackWrite()
    {
        var platform = new Platform();
        var clock = new ManualClock();
        using var session = new CpuSetDistribution(platform, Browser, clock);
        Assert.Equal(CpuSetStatus.Applied, session.Apply(session.Review(), 7).Status);
        platform.Write = _ => false;
        clock.Elapsed = CpuSetDistribution.Duration;
        Assert.Equal(new CpuSetReceipt(CpuSetStatus.Unverified, true), session.Tick());
        Assert.Equal(new CpuSetReceipt(CpuSetStatus.Unverified, true), session.Tick());
        Assert.Equal(new CpuSetReceipt(CpuSetStatus.Unverified, false), session.EndSession());
        Assert.Equal(2, platform.Writes.Count);
    }

    private sealed class ManualClock : TimeProvider
    {
        public TimeSpan Elapsed { private get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Elapsed.Ticks;
    }

    private sealed class Release(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    private sealed class Platform : ICpuSetPlatform
    {
        public CpuSetTopology? Topology { get; set; } = Hybrid();
        public CpuSetProcessObservation State { get; set; } = new(CpuSetTargetState.Eligible, Browser,
            CpuSetOtherPolicy.WindowsDefault, new(0, 0b11111, 0b11111), [], VerifiedWindow: true);
        public Func<ImmutableArray<uint>, bool>? Write { get; set; }
        public Action? OnWriterOpen { get; set; }
        public List<ImmutableArray<uint>> Writes { get; } = [];
        public int Opened { get; private set; }
        public int WriterOpened { get; private set; }
        public int Disposed { get; private set; }
        public int TopologyReads { get; private set; }
        public bool DenyRead { get; set; }

        public CpuSetTopology? ReadTopology() { ++TopologyReads; return Topology; }

        public ICpuSetProcessScope? Open(CpuSetProcessIdentity expected, bool forWrite)
        {
            Assert.Equal(Browser, expected);
            ++Opened;
            if (forWrite) { ++WriterOpened; OnWriterOpen?.Invoke(); }
            return new Scope(this, forWrite);
        }

        private sealed class Scope(Platform owner, bool forWrite) : ICpuSetProcessScope
        {
            private bool _disposed;
            public CpuSetProcessObservation Observe()
            {
                Assert.False(_disposed);
                return owner.DenyRead ? throw new UnauthorizedAccessException("fixture") : owner.State;
            }

            public bool TrySetDefaults(ImmutableArray<uint> ids, CpuSetTopology? reviewedTopology = null)
            {
                Assert.False(_disposed);
                Assert.True(forWrite);
                if (!ids.IsEmpty && !ProcessPowerNative.MatchesReviewedCpuSetTopology(owner.Topology, reviewedTopology, ids))
                    return false;
                owner.Writes.Add(ids);
                if (owner.Write is { } write) return write(ids);
                // Windows can return the CPU Set IDs in another order; exact membership matters.
                owner.State = owner.State with { DefaultSets = ids.Reverse().ToImmutableArray() };
                return true;
            }

            public void Dispose()
            {
                Assert.False(_disposed);
                _disposed = true;
                ++owner.Disposed;
            }
        }
    }
}
