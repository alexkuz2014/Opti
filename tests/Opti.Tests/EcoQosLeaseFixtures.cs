using Opti.Core.Stutter;
using Opti.Native;
using Opti.Workflow.Adaptive.EcoQos;

namespace Opti.Tests;

internal enum EcoQosFixturePublication { Accept, RefuseBefore, CommitThenUnconfirmed }
internal sealed class EcoQosMemoryJournalFixture : IEcoQosJournalDirectory
{
    private readonly object _sync = new();
    private readonly Dictionary<(int, EcoQosJournalPhase), EcoQosStoredRecord> _rows = [];
    internal bool Unverified { get; set; }
    internal Func<int, EcoQosJournalPhase, EcoQosFixturePublication>? Publication { get; set; }
    internal Action<int, EcoQosJournalPhase>? OnPublished { get; set; }
    internal List<string> Events { get; } = [];
    public EcoQosJournalCustody Custody => EcoQosJournalCustody.SyntheticMemoryFixture;
    public IReadOnlyList<EcoQosStoredRecord>? ReadAll()
    {
        lock (_sync) return Unverified ? null : _rows.Values.Select(r => r with { Bytes = r.Bytes.ToArray() }).ToArray();
    }
    public bool TryPublish(int slot, EcoQosJournalPhase phase, ReadOnlyMemory<byte> record)
    {
        lock (_sync)
        {
            if (Unverified || _rows.ContainsKey((slot, phase))) return false;
            var action = Publication?.Invoke(slot, phase) ?? EcoQosFixturePublication.Accept;
            if (action == EcoQosFixturePublication.RefuseBefore) return false;
            _rows.Add((slot, phase), new(slot, phase, record.ToArray()));
            Events.Add(phase.ToString()); OnPublished?.Invoke(slot, phase);
            return action == EcoQosFixturePublication.Accept;
        }
    }
    internal void Inject(EcoQosStoredRecord entry) { lock (_sync) _rows[(entry.Slot, entry.Phase)] = entry; }
}

internal enum EcoQosFixtureWrite { Accepted, Refused, UnconfirmedAfterWrite, ThrowBefore }
internal sealed class EcoQosSyntheticClock : TimeProvider
{
    internal DateTimeOffset Utc { get; set; } = new(2026, 12, 28, 8, 0, 0, TimeSpan.Zero);
    internal long Tick { get; set; } = TimeSpan.TicksPerSecond;
    public override DateTimeOffset GetUtcNow() => Utc;
    public override long GetTimestamp() => Tick;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    internal void Advance(TimeSpan delta) { Utc += delta; Tick += delta.Ticks; }
}

/// <summary>Invented process state only. The CAS revision/lease owner is independent in this fixture;
/// no real Windows API can currently supply the same guarantee. Never opens a real process.</summary>
internal sealed class EcoQosSyntheticTargetSource : IEcoQosTrialSource
{
    internal readonly EcoQosOwnerScope Owner = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 7);
    internal readonly ReplayProcessIdentity Game = new(991011, 123456);
    internal BackgroundFocusProcess Target { get; set; } = new(BackgroundFocusApp.Paint, 991012, 234567, 7, (nint)77);
    internal EcoQosTrialContext Context { get; set; }
    internal EcoQosPowerTuple? Policy { get; set; } = EcoQosPowerTuple.Original;
    internal long Revision { get; set; } = 11;
    internal Guid? OwnedLease { get; set; }
    internal bool? Background { get; set; } = true;
    internal bool Exited { get; set; }
    internal bool DenyRead { get; set; }
    internal bool DenyOpen { get; set; }
    internal bool DuplicateTargets { get; set; }
    internal EcoQosTrialSourceKind SourceKind { get; set; } = EcoQosTrialSourceKind.SyntheticFixture;
    internal EcoQosFixtureWrite ApplyResult { get; set; } = EcoQosFixtureWrite.Accepted;
    internal EcoQosFixtureWrite RestoreResult { get; set; } = EcoQosFixtureWrite.Accepted;
    internal Action? BeforeApply, AfterApply, BeforeRestore, AfterRestore;
    internal int OpenCalls, ContextReads, ReviewReads, ReadCalls, ApplyCalls, RestoreCalls, Disposals;
    internal List<string> Events { get; } = [];
    internal EcoQosSyntheticTargetSource() => Context = new(Owner, Game, true, true);
    public EcoQosTrialSourceKind Kind => SourceKind;
    public EcoQosTrialContext? ReadContext() { ContextReads++; return Context; }
    public IReadOnlyList<BackgroundFocusProcess>? ReviewTargets() { ReviewReads++; return DuplicateTargets ? [Target, Target] : [Target]; }
    public IEcoQosLeaseTarget? OpenExact(BackgroundFocusProcess expected)
    {
        OpenCalls++;
        return !DenyOpen && expected == Target && Policy == EcoQosPowerTuple.Original && !Exited ? new Held(this, expected) : null;
    }
    private EcoQosTargetObservation? Snapshot() => DenyRead ? null : Exited
        ? new(Target, Owner, null, false, 0, OriginalLifetimeExited: true)
        : new(Target, Owner, Policy, Background, Revision, OwnedLease);
    internal void External(EcoQosPowerTuple? policy, Guid? lease = null) { Policy = policy; OwnedLease = lease; Revision++; }

    private sealed class Held(EcoQosSyntheticTargetSource source, BackgroundFocusProcess identity) : IEcoQosLeaseTarget
    {
        private bool _disposed;
        public BackgroundFocusProcess Identity => identity;
        public EcoQosTargetObservation? Read() { source.ReadCalls++; source.Events.Add("read"); return _disposed ? null : source.Snapshot(); }
        public BackgroundFocusWrite EnableFromSystemManaged(EcoQosTargetObservation expected, Guid lease)
        {
            source.ApplyCalls++; source.Events.Add("apply"); source.BeforeApply?.Invoke();
            if (_disposed || source.Snapshot() != expected || expected.Identity != identity || expected.Policy != EcoQosPowerTuple.Original || expected.IsBackground != true || expected.OwnedLease is not null ||
                source.ApplyResult == EcoQosFixtureWrite.Refused) return BackgroundFocusWrite.Refused;
            if (source.ApplyResult == EcoQosFixtureWrite.ThrowBefore) throw new IOException("Synthetic unavailable");
            source.Revision++; source.Policy = EcoQosPowerTuple.Applied; source.OwnedLease = lease; source.AfterApply?.Invoke();
            return source.ApplyResult == EcoQosFixtureWrite.Accepted ? BackgroundFocusWrite.Accepted : BackgroundFocusWrite.Unconfirmed;
        }
        public BackgroundFocusWrite RestoreSystemManaged(EcoQosTargetObservation expected, Guid lease)
        {
            source.RestoreCalls++; source.Events.Add("restore"); source.BeforeRestore?.Invoke();
            if (_disposed || source.Snapshot() != expected || expected.Identity != identity || expected.Policy != EcoQosPowerTuple.Applied || expected.OwnedLease != lease ||
                source.RestoreResult == EcoQosFixtureWrite.Refused) return BackgroundFocusWrite.Refused;
            if (source.RestoreResult == EcoQosFixtureWrite.ThrowBefore) throw new IOException("Synthetic unavailable");
            source.Revision++; source.Policy = EcoQosPowerTuple.Original; source.OwnedLease = null; source.AfterRestore?.Invoke();
            return source.RestoreResult == EcoQosFixtureWrite.Accepted ? BackgroundFocusWrite.Accepted : BackgroundFocusWrite.Unconfirmed;
        }
        public void Dispose() { if (!_disposed) { _disposed = true; source.Disposals++; } }
    }
}
