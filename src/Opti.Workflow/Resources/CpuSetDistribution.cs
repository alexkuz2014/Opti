using System.Collections.Immutable;
using System.ComponentModel;
using System.Security;
using Opti.Native;

namespace Opti.Workflow.Resources;

/// <summary>Origin must be a positively verified, allowlisted desktop application, not a name/PID guess.</summary>
public sealed record CpuSetProcessIdentity(int Pid, long CreatedAtFileTimeUtc, int SessionId, string UserKey, string ImageKey);

public enum CpuSetTargetState { Unavailable, Eligible, Ineligible, Exited }
public enum CpuSetOtherPolicy { Unknown, WindowsDefault, Explicit }
public sealed record CpuSetAffinity(ushort Group, ulong ProcessMask, ulong ActiveMask);
public sealed record CpuSetProcessObservation(CpuSetTargetState State, CpuSetProcessIdentity? Identity = null,
    CpuSetOtherPolicy OtherPolicy = CpuSetOtherPolicy.Unknown, CpuSetAffinity? Affinity = null,
    ImmutableArray<uint> DefaultSets = default, bool VerifiedWindow = false);

/// <summary>
/// A single underlying process object. The platform must revalidate same interactive user/session,
/// permitted signed app identity and non-protection on that handle; no reopened PID-only writes.
/// Eligible denotes identity/custody, not an unrestricted scheduling policy. Only a new apply
/// needs an eligible window; an owned undo can follow the same live object after its window closes.
/// Unknown policy or unreadable defaults must not be reported as Windows defaults.
/// </summary>
public interface ICpuSetProcessScope : IDisposable
{
    CpuSetProcessObservation Observe();

    /// <summary>Process-default CPU Sets only. Non-empty assignments require the exact reviewed topology at the final writer read.
    /// An empty array restores OS default; no topology token required. Never writes thread or hard affinity.</summary>
    bool TrySetDefaults(ImmutableArray<uint> ids, CpuSetTopology? reviewedTopology = null);
}

public interface ICpuSetPlatform
{
    CpuSetTopology? ReadTopology();

    /// <summary>Implementations must positively recognize the target before allowing a setter on its handle.</summary>
    ICpuSetProcessScope? Open(CpuSetProcessIdentity expected, bool forWrite);
}

public enum CpuSetStatus
{
    Ready, TopologyUnavailable, UnsupportedTopology, NoSafeChoice, Ineligible, ExistingPolicy, ReviewAgain,
    LeaseOutstanding, Applied, Unchanged, Unverified, OtherSelectionKept, ProcessExited, Restored, AlreadyOriginal,
    NoLease, Closed, Active, ActionInUse,
}

public sealed record CpuSetChoice(byte EfficiencyClass, int Cores, ImmutableArray<uint> Ids)
{
    public int LogicalProcessors => Ids.Length;
}

public sealed record CpuSetReview(CpuSetStatus Status, CpuSetTopology? Topology, ImmutableArray<CpuSetChoice> Choices);
public sealed record CpuSetReceipt(CpuSetStatus Status, bool HasLease);

/// <summary>
/// One explicit, in-memory CPU Sets lease. No background apply, retries, persistence or elevation.
/// CPU Sets are soft process defaults, not exclusive core isolation or a measured speedup.
/// </summary>
public sealed class CpuSetDistribution(ICpuSetPlatform platform, CpuSetProcessIdentity? selection = null,
    TimeProvider? clock = null, Func<IDisposable?>? acquireAction = null) : IDisposable
{
    public static readonly TimeSpan Duration = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ReviewLifetime = TimeSpan.FromMinutes(2);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private sealed record ReviewState(CpuSetReview Review, CpuSetProcessIdentity Identity,
        ImmutableArray<uint> Before, long When);
    private sealed class Lease(ICpuSetProcessScope scope, ReviewState reviewed, ImmutableArray<uint> after, long since, IDisposable? gate)
    {
        public ICpuSetProcessScope Scope { get; } = scope;
        public CpuSetProcessIdentity Identity { get; } = reviewed.Identity;
        public ImmutableArray<uint> Before { get; } = reviewed.Before;
        public ImmutableArray<uint> After { get; } = after;
        public bool Accepted { get; set; }
        public bool Ending { get; set; }
        public bool RestoreAttempted { get; set; }
        public long Since { get; } = since;
        public IDisposable? Action { get; } = gate;
    }

    private readonly object _gate = new();
    private ReviewState? _reviewed;
    private Lease? _lease;
    private bool _closed;

    public CpuSetReview Review() => selection is { } identity ? Review(identity) :
        new(CpuSetStatus.Ineligible, null, []);

    public void ClearReview()
    {
        lock (_gate) _reviewed = null;
    }

    public CpuSetReview Review(CpuSetProcessIdentity identity)
    {
        lock (_gate)
        {
            _reviewed = null;
            if (_closed) return new(CpuSetStatus.Closed, null, []);
            if (_lease is not null) return new(CpuSetStatus.LeaseOutstanding, null, []);
            if (selection is { } bound && identity != bound || identity.Pid <= 0 || identity.Pid == Environment.ProcessId || identity.SessionId <= 0 ||
                identity.CreatedAtFileTimeUtc <= 0 || !KnownKey(identity.UserKey) || !KnownKey(identity.ImageKey))
                return new(CpuSetStatus.Ineligible, null, []);

            var topology = Try(platform.ReadTopology, null);
            if (topology is null) return new(CpuSetStatus.TopologyUnavailable, null, []);
            if (topology.Groups.Length != 1 || topology.Groups[0].Classes.Length < 2)
                return new(CpuSetStatus.UnsupportedTopology, topology, []);
            var choices = Choices(topology);
            if (choices.IsEmpty) return new(CpuSetStatus.NoSafeChoice, topology, []);

            using var scope = Try(() => platform.Open(identity, forWrite: false), null);
            if (scope is null) return new(CpuSetStatus.Ineligible, topology, []);
            var state = Observe(scope);
            var status = CanPlace(state, identity, topology);
            if (status != CpuSetStatus.Ready) return new(status, topology, []);
            var review = new CpuSetReview(CpuSetStatus.Ready, topology, choices);
            _reviewed = new(review, identity, state.DefaultSets, _clock.GetTimestamp());
            return review;
        }
    }

    /// <summary>Consumes the exact displayed review after separate user confirmation. Never re-plans a late change.</summary>
    public CpuSetReceipt Apply(CpuSetReview review, byte efficiencyClass)
    {
        lock (_gate)
        {
            if (_closed) return Result(CpuSetStatus.Closed);
            if (_lease is not null) return Result(CpuSetStatus.LeaseOutstanding);
            var expected = _reviewed;
            _reviewed = null;
            if (expected is null || !ReferenceEquals(expected.Review, review) ||
                _clock.GetElapsedTime(expected.When) >= ReviewLifetime ||
                review.Choices.FirstOrDefault(c => c.EfficiencyClass == efficiencyClass) is not { } choice)
                return Result(CpuSetStatus.ReviewAgain);

            var topology = Try(platform.ReadTopology, null);
            if (topology is null || !topology.Entries.SequenceEqual(review.Topology!.Entries))
                return Result(CpuSetStatus.ReviewAgain);

            IDisposable? action = acquireAction is null ? null : Try(acquireAction, null);
            if (acquireAction is not null && action is null) return Result(CpuSetStatus.ActionInUse);
            ICpuSetProcessScope? scope = null;
            bool leased = false;
            try
            {
                scope = Try(() => platform.Open(expected.Identity, forWrite: true), null);
                if (scope is null) return Result(CpuSetStatus.Ineligible);
                var before = Observe(scope);
                var status = CanPlace(before, expected.Identity, topology);
                if (status != CpuSetStatus.Ready) return Result(status);
                if (!SameSelection(before.DefaultSets, expected.Before)) return Result(CpuSetStatus.ReviewAgain);

                var lease = _lease = new Lease(scope, expected, choice.Ids, _clock.GetTimestamp(), action);
                leased = true;
                // The Windows API has no native compare-and-swap. Read on this same handle immediately
                // before setting and require readback; a simultaneous external change can still race it.
                lease.Accepted = Try(() => scope.TrySetDefaults(lease.After, review.Topology), false);
                var after = Observe(scope);
                if (after.State == CpuSetTargetState.Exited) return Finish(CpuSetStatus.ProcessExited);
                if (!CanInspect(after, lease.Identity)) return Result(CpuSetStatus.Unverified);
                if (SameSelection(after.DefaultSets, lease.Before)) return Finish(CpuSetStatus.Unchanged);
                if (!SameSelection(after.DefaultSets, lease.After)) return Finish(CpuSetStatus.OtherSelectionKept);
                if (lease.Accepted && !StillBackground(after, lease)) return RestoreCore();
                return Result(lease.Accepted ? CpuSetStatus.Applied : CpuSetStatus.Unverified);
            }
            finally
            {
                if (!leased)
                {
                    if (scope is not null) Release(scope);
                    if (action is not null) Release(action);
                }
            }
        }
    }

    /// <summary>Host polls while the lease is present. Never starts a new policy or repeats a rollback write.</summary>
    public CpuSetReceipt Tick()
    {
        lock (_gate)
        {
            if (_closed) return Result(CpuSetStatus.Closed);
            if (_lease is not { } lease) return Result(CpuSetStatus.NoLease);
            var current = Observe(lease.Scope);
            if (current.State == CpuSetTargetState.Exited) return Finish(CpuSetStatus.ProcessExited);
            if (!lease.Ending && _clock.GetElapsedTime(lease.Since) < Duration && StillBackground(current, lease))
                return Result(CpuSetStatus.Active);
            return RestoreCore();
        }
    }

    /// <summary>Only the exact accepted process-default assignment can be undone. No attempts against a new PID owner.</summary>
    public CpuSetReceipt Restore()
    {
        lock (_gate)
        {
            _reviewed = null;
            return _closed ? Result(CpuSetStatus.Closed) : RestoreCore();
        }
    }

    /// <summary>One conditional restore on normal exit; callers must surface Unverified. A crash cannot clean up the lease.</summary>
    public CpuSetReceipt EndSession()
    {
        lock (_gate)
        {
            if (_closed) return Result(CpuSetStatus.Closed);
            _closed = true;
            _reviewed = null;
            var result = RestoreCore();
            // Always release the native object even if the exact original isn't verified. Any
            // remaining process default lasts only until that application process exits.
            return Finish(result.Status);
        }
    }

    public void Dispose() => EndSession();

    private CpuSetReceipt RestoreCore()
    {
        if (_lease is not { } lease) return Result(CpuSetStatus.NoLease);
        lease.Ending = true;
        var current = Observe(lease.Scope);
        if (current.State == CpuSetTargetState.Exited) return Finish(CpuSetStatus.ProcessExited);
        if (!CanInspect(current, lease.Identity)) return Result(CpuSetStatus.Unverified);
        if (SameSelection(current.DefaultSets, lease.Before)) return Finish(CpuSetStatus.AlreadyOriginal);
        if (!lease.Accepted || !SameSelection(current.DefaultSets, lease.After))
            return Finish(CpuSetStatus.OtherSelectionKept);

        if (lease.RestoreAttempted) return Result(CpuSetStatus.Unverified);
        lease.RestoreAttempted = true;
        bool accepted = Try(() => lease.Scope.TrySetDefaults(lease.Before), false);
        var after = Observe(lease.Scope);
        if (after.State == CpuSetTargetState.Exited) return Finish(CpuSetStatus.ProcessExited);
        if (!CanInspect(after, lease.Identity)) return Result(CpuSetStatus.Unverified);
        if (SameSelection(after.DefaultSets, lease.Before))
            return Finish(accepted ? CpuSetStatus.Restored : CpuSetStatus.AlreadyOriginal);
        if (!SameSelection(after.DefaultSets, lease.After)) return Finish(CpuSetStatus.OtherSelectionKept);
        return Result(CpuSetStatus.Unverified);
    }

    private static ImmutableArray<CpuSetChoice> Choices(CpuSetTopology topology)
    {
        var entries = topology.Entries;
        // Don't split SMT siblings or claim a class if some of its sets aren't usable.
        return entries.GroupBy(e => e.EfficiencyClass).OrderBy(g => g.Key)
            .Where(g => g.All(e => e.CanSelect) && entries.Any(e => e.EfficiencyClass != g.Key && e.CanSelect))
            .Select(g => new CpuSetChoice(g.Key, g.Select(e => e.CoreIndex).Distinct().Count(),
                g.Select(e => e.Id).Order().ToImmutableArray()))
            .Where(c => c.Cores >= 2).ToImmutableArray();
    }

    private static CpuSetStatus CanPlace(CpuSetProcessObservation state, CpuSetProcessIdentity expected, CpuSetTopology topology)
    {
        if (state.State == CpuSetTargetState.Exited) return CpuSetStatus.ProcessExited;
        if (state.State == CpuSetTargetState.Ineligible ||
            state.Identity is { } actual && actual != expected) return CpuSetStatus.Ineligible;
        if (state.State == CpuSetTargetState.Eligible && !state.VerifiedWindow) return CpuSetStatus.Ineligible;
        if (!CanInspect(state, expected) || state.OtherPolicy == CpuSetOtherPolicy.Unknown || state.Affinity is not { } affinity)
            return CpuSetStatus.Unverified;

        ulong verifiedMask = 0;
        foreach (var e in topology.Entries) verifiedMask |= 1UL << e.LogicalIndex;
        if (state.OtherPolicy != CpuSetOtherPolicy.WindowsDefault || !state.DefaultSets.IsEmpty ||
            affinity.Group != topology.Groups[0].Group || affinity.ProcessMask != verifiedMask || affinity.ActiveMask != verifiedMask)
            return CpuSetStatus.ExistingPolicy;
        return CpuSetStatus.Ready;
    }

    private static bool CanInspect(CpuSetProcessObservation state, CpuSetProcessIdentity expected) =>
        state.State == CpuSetTargetState.Eligible && state.Identity == expected &&
        !state.DefaultSets.IsDefault && state.DefaultSets.Length <= 4096 &&
        state.DefaultSets.Distinct().Count() == state.DefaultSets.Length;

    private static bool StillBackground(CpuSetProcessObservation state, Lease lease) =>
        lease.Accepted && CanInspect(state, lease.Identity) && state.VerifiedWindow &&
        state.OtherPolicy == CpuSetOtherPolicy.WindowsDefault && SameSelection(state.DefaultSets, lease.After);

    private static bool SameSelection(ImmutableArray<uint> left, ImmutableArray<uint> right) =>
        left.Length == right.Length && left.Order().SequenceEqual(right.Order());

    private static bool KnownKey(string key) =>
        !string.IsNullOrWhiteSpace(key) && key.Length <= 4096 && !key.Any(char.IsControl);

    private CpuSetReceipt Result(CpuSetStatus status) => new(status, _lease is not null);
    private CpuSetReceipt Finish(CpuSetStatus status)
    {
        var active = _lease;
        _lease = null;
        if (active is not null)
        {
            Release(active.Scope);
            if (active.Action is not null) Release(active.Action);
        }
        return Result(status);
    }

    private static CpuSetProcessObservation Observe(ICpuSetProcessScope scope) =>
        Try(scope.Observe, new CpuSetProcessObservation(CpuSetTargetState.Unavailable));

    private static void Release(IDisposable scope) => Try(() => { scope.Dispose(); return true; }, false);

    private static T Try<T>(Func<T> operation, T fallback)
    {
        try { return operation(); }
        catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException or IOException or SecurityException
            or InvalidOperationException or NotSupportedException or EntryPointNotFoundException or DllNotFoundException)
        { return fallback; }
    }
}
