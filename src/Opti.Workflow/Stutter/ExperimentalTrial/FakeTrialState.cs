namespace Opti.Workflow.Stutter.ExperimentalTrial;

// Never substitute an operating-system backend. The sealed implementation owns one invented value.
internal sealed class FakeTrialBackend
{
    private readonly object _sync = new();
    private TrialSnapshot _snapshot;
    internal TrialContext Context { get; set; }
    internal bool Readable { get; set; } = true;
    internal FakeWriteBehavior ApplyBehavior { get; set; } = FakeWriteBehavior.Accepted;
    internal FakeWriteBehavior RestoreBehavior { get; set; } = FakeWriteBehavior.Accepted;
    internal bool LoseReadbackAfterApply { get; set; }
    internal bool LoseReadbackAfterRestore { get; set; }
    internal int Reads { get; private set; }
    internal int ApplyAttempts { get; private set; }
    internal int RestoreAttempts { get; private set; }

    internal FakeTrialBackend(TrialTarget target, TrialContext context)
    {
        _snapshot = new(target, 0, TrialValue.Original, null);
        Context = context;
    }

    internal TrialSnapshot? Read()
    {
        lock (_sync)
        {
            Reads++;
            return Readable && Context.OwnerVerified ? _snapshot : null;
        }
    }

    internal FakeWriteResult Apply(TrialIntent intent)
    {
        lock (_sync)
        {
            ApplyAttempts++;
            if (!Readable || Context != new TrialContext(TrialSource.SyntheticTargeted, true, true, true)
                || _snapshot != intent.Before) return FakeWriteResult.Refused;
            var result = Write(intent.Applied, ApplyBehavior);
            if (result != FakeWriteResult.Refused && LoseReadbackAfterApply) Readable = false;
            return result;
        }
    }

    internal FakeWriteResult Restore(TrialIntent intent)
    {
        lock (_sync)
        {
            RestoreAttempts++;
            // Compare-and-set is possible on this invented value only, not a claim about a Windows API.
            if (!Readable || !Context.OwnerVerified || _snapshot != intent.Applied) return FakeWriteResult.Refused;
            var result = Write(intent.Restored, RestoreBehavior);
            if (result != FakeWriteResult.Refused && LoseReadbackAfterRestore) Readable = false;
            return result;
        }
    }

    private FakeWriteResult Write(TrialSnapshot value, FakeWriteBehavior behavior)
    {
        if (behavior is not (FakeWriteBehavior.Accepted or FakeWriteBehavior.Unconfirmed or FakeWriteBehavior.AcceptedWithoutChange))
            return FakeWriteResult.Refused;
        if (behavior is FakeWriteBehavior.Accepted or FakeWriteBehavior.Unconfirmed) _snapshot = value;
        return behavior == FakeWriteBehavior.Unconfirmed ? FakeWriteResult.Unconfirmed : FakeWriteResult.Accepted;
    }

    // Only tests and the fixed demo use this as an independent change to the invented value.
    internal void Replace(TrialTarget target, TrialValue value)
    {
        lock (_sync) _snapshot = new(target, checked(_snapshot.Revision + 1), value, null);
    }
}

internal sealed record FakeTrialJournalRow(TrialIntent Intent, bool ApplyReadback, bool Retired, bool RestoreReadback);
internal readonly record struct FakeTrialJournalView(bool Available, FakeTrialJournalRow? Row)
{
    internal bool CanStart => Available && Row is null or { Retired: true };
}

// One memory-only row; unavailable storage must remain distinguishable from no outstanding intent.
internal sealed class FakeTrialJournal
{
    private readonly object _sync = new();
    private FakeTrialJournalRow? _row;
    internal bool Readable { get; set; } = true;
    internal bool AllowAppend { get; set; } = true;
    internal bool AllowMarkApplied { get; set; } = true;
    internal bool AllowRetire { get; set; } = true;
    internal bool LoseAppendAcknowledgement { get; set; }
    internal int AppendAttempts { get; private set; }
    internal int MarkAttempts { get; private set; }
    internal int RetireAttempts { get; private set; }

    internal FakeTrialJournalView Read()
    {
        lock (_sync) return new(Readable, Readable ? _row : null);
    }

    internal bool Append(TrialIntent intent)
    {
        lock (_sync)
        {
            AppendAttempts++;
            if (!Readable || !AllowAppend || _row is { Retired: false }) return false;
            _row = new(intent, false, false, false);
            return !LoseAppendAcknowledgement;
        }
    }

    internal bool MarkApplied(TrialIntent intent)
    {
        lock (_sync)
        {
            MarkAttempts++;
            if (!Readable || !AllowMarkApplied || _row is not { Retired: false, ApplyReadback: false } row || row.Intent != intent)
                return false;
            _row = row with { ApplyReadback = true };
            return true;
        }
    }

    internal bool Retire(TrialIntent intent, bool restored)
    {
        lock (_sync)
        {
            RetireAttempts++;
            if (!Readable || !AllowRetire || _row is not { Retired: false } row || row.Intent != intent
                || !restored && row.ApplyReadback) return false;
            _row = row with { Retired = true, RestoreReadback = restored };
            return true;
        }
    }
}

internal sealed class FakeTrialClock
{
    internal long Now { get; private set; } = 1;
    internal void Advance(TimeSpan delta)
    {
        if (delta < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(delta));
        Now = checked(Now + delta.Ticks);
    }
}
