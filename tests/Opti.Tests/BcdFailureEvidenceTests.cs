using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.Native;

namespace Opti.Tests;

/// <summary>All operations use in-memory state and synthetic process results. Never instantiate or run WindowsBcdBackend.</summary>
public sealed class BcdFailureEvidenceTests
{
    private const string Private = "PRIVATE_BCD_FIXTURE_MARKER";
    private static readonly string Clock = Targets.Bcd("useplatformclock");

    [Theory]
    [InlineData(BcdFailureReason.ProcessAccessDenied)]
    [InlineData(BcdFailureReason.ProcessUnavailable)]
    [InlineData(BcdFailureReason.TimedOut)]
    public void ProcessBoundaryUsesTypedReasonWithoutRawException(BcdFailureReason expected)
    {
        Exception error = expected switch
        {
            BcdFailureReason.ProcessAccessDenied => new System.ComponentModel.Win32Exception(5, Private),
            BcdFailureReason.ProcessUnavailable => new System.ComponentModel.Win32Exception(2, Private),
            _ => new TimeoutException(Private),
        };
        var ex = Assert.Throws<BcdBackendFailureException>(() => BcdProcess.Run(() => throw error));
        Assert.Equal(expected, ex.Reason);
        Assert.Null(ex.ProcessExitCode);
        Assert.DoesNotContain(Private, ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void FailedProcessExitIsNotAClaimAboutAccessOrActualState()
    {
        var ex = Assert.Throws<BcdBackendFailureException>(() =>
            BcdProcess.RequireSuccess(new ProcessResult(5, Private, Private)));
        Assert.Equal(BcdFailureReason.NonzeroExit, ex.Reason);
        Assert.Equal(5, ex.ProcessExitCode);
        Assert.DoesNotContain(Private, ex.ToString());
    }

    [Theory]
    [InlineData(1, BcdFailurePhase.InitialRead)]
    [InlineData(2, BcdFailurePhase.BeforeWrite)]
    public void UnknownReadBeforeWriteIsFailureNotMissingOrNoOp(int atRead, BcdFailurePhase phase)
    {
        var backend = new BcdFixture { FailReadAt = atRead };
        var journal = new InMemoryChangeJournal();
        var (report, row) = Apply(backend, journal);
        Assert.Equal(FixOutcome.Failed, row.Outcome);
        Assert.Equal(new BcdFailureEvidence(phase, BcdFailureReason.SnapshotUnrecognized, 0), row.BcdFailure);
        Assert.Equal(0, backend.Writes);
        Assert.Empty(journal.GetAll());
        Assert.Empty(row.Changes);
        Assert.Null(row.Compensation);
        Assert.False(report.RebootRequired);
        Assert.Equal(StateValue.Str("Yes"), backend.Current);
    }

    [Fact]
    public void VerifiedMissingValuesAreNoOpWithoutDiagnosticOrReboot()
    {
        var backend = new BcdFixture { Current = StateValue.Missing };
        var journal = new InMemoryChangeJournal();
        var (report, row) = Apply(backend, journal);
        Assert.Equal(FixOutcome.NothingToChange, row.Outcome);
        Assert.Null(row.BcdFailure);
        Assert.Equal(2, backend.Reads);
        Assert.Equal(0, backend.Writes);
        Assert.Empty(journal.GetAll());
        Assert.False(report.RebootRequired);
    }

    [Fact]
    public void BitLockerGuardRemainsIndependentAndDoesNotReadOrWrite()
    {
        var profile = new SystemProfile { Security = { BitLockerOnSystemDrive = true } };
        var backend = new BcdFixture();
        var (_, row) = Apply(backend, new InMemoryChangeJournal(), profile);
        Assert.Equal(FixOutcome.Failed, row.Outcome);
        Assert.Equal(new BcdFailureEvidence(BcdFailurePhase.Guard, BcdFailureReason.AcknowledgementRequired), row.BcdFailure);
        Assert.Equal(0, backend.Reads);
        Assert.Equal(0, backend.Writes);
    }

    [Fact]
    public void JournalFailureDoesNotReachBackendWrite()
    {
        var backend = new BcdFixture();
        var journal = new FailedIntentJournal();
        var (_, row) = Apply(backend, journal);
        Assert.Equal(FixOutcome.Failed, row.Outcome);
        Assert.Equal(new BcdFailureEvidence(BcdFailurePhase.JournalIntent, BcdFailureReason.JournalIntentUnconfirmed), row.BcdFailure);
        Assert.Empty(row.Changes);
        Assert.Equal(0, backend.Writes);
        Assert.Empty(journal.GetAll());
    }

    [Fact]
    public void FailedWriteWithReadbackOfOriginalRemovesOnlyOwnIntentWithoutRetry()
    {
        var backend = new BcdFixture { FailWrite = true };
        var journal = new InMemoryChangeJournal();
        var (report, row) = Apply(backend, journal);
        Assert.Equal(FixOutcome.Failed, row.Outcome);
        Assert.Equal(new BcdFailureEvidence(BcdFailurePhase.Write, BcdFailureReason.NonzeroExit, 1), row.BcdFailure);
        Assert.Equal(1, backend.Writes);
        Assert.Equal(StateValue.Str("Yes"), backend.Current);
        Assert.Empty(journal.GetAll());
        Assert.Empty(row.Changes);
        Assert.Empty(row.Unverified);
        Assert.Null(row.Compensation);
        Assert.False(report.RebootRequired);
    }

    [Theory]
    [InlineData(true, BcdFailureReason.SnapshotUnrecognized)]
    [InlineData(false, BcdFailureReason.StateMismatch)]
    public void AcceptedWriteWithUnverifiedReadbackKeepsJournalAndDoesNotRetry(bool readThrows, BcdFailureReason reason)
    {
        var backend = new BcdFixture { FailReadAt = readThrows ? 3 : 0, IgnoreWrite = !readThrows };
        var journal = new InMemoryChangeJournal();
        var (report, row) = Apply(backend, journal);
        Assert.Equal(FixOutcome.Unverified, row.Outcome);
        Assert.Equal(new BcdFailureEvidence(BcdFailurePhase.Readback, reason, readThrows ? 0 : null), row.BcdFailure);
        Assert.Equal(1, backend.Writes);
        Assert.Single(journal.GetAll());
        Assert.Single(row.Changes);
        Assert.Single(row.Unverified);
        Assert.Null(row.Compensation);
        Assert.True(report.RebootRequired); // existing conservative behavior
    }

    [Fact]
    public void FailureAfterChangedStateKeepsPrimaryEvidenceThroughExistingCompensation()
    {
        var backend = new BcdFixture { FailDeleteAfterChange = true };
        var journal = new InMemoryChangeJournal();
        var (report, row) = Apply(backend, journal);
        Assert.Equal(FixOutcome.Failed, row.Outcome);
        Assert.Equal(new BcdFailureEvidence(BcdFailurePhase.Write, BcdFailureReason.NonzeroExit, 1), row.BcdFailure);
        Assert.Equal(StateValue.Str("Yes"), backend.Current);
        Assert.Equal(2, backend.Writes); // original attempt and existing scoped compensation, never a retry
        Assert.Single(Assert.IsType<RollbackReport>(row.Compensation).Restored);
        Assert.Empty(row.Changes);
        Assert.True(Assert.Single(journal.GetAll()).RolledBack);
        Assert.False(report.RebootRequired);
    }

    [Fact]
    public void RestorePointWarningAloneDoesNotImplyBcdFailure()
    {
        var backend = new BcdFixture { Current = StateValue.Missing };
        var report = new ApplyService(new BackendRegistry([backend]), new InMemoryChangeJournal(), new UnavailableRestorePoint())
            .Apply(new SystemProfile(), [new BcdTimersResetFix()], UserGoal.LowLatency, sessionId: "fixture");
        var row = Assert.Single(report.Results);
        Assert.Equal(FixOutcome.NothingToChange, row.Outcome);
        Assert.Null(row.BcdFailure);
        Assert.Null(report.RestorePoint);
        Assert.NotNull(report.RestorePointWarning);
        Assert.Equal(0, backend.Writes);
    }

    private sealed class UnavailableRestorePoint : IRestorePointService
    {
        public string? TryCreate(string description, out string? error) { error = Private; return null; }
    }

    [Fact]
    public void SuccessfulReadbackRetainsExistingAppliedResultWithoutFailureEvidence()
    {
        var backend = new BcdFixture();
        var journal = new InMemoryChangeJournal();
        var (report, row) = Apply(backend, journal);
        Assert.Equal(FixOutcome.Applied, row.Outcome);
        Assert.Null(row.BcdFailure);
        Assert.Single(row.Changes);
        Assert.Empty(row.Unverified);
        Assert.True(report.RebootRequired);
        Assert.Equal(1, backend.Writes);
        Assert.Equal(StateValue.Missing, backend.Current);
        Assert.Equal(StateValue.Str("Yes"), Assert.Single(journal.GetAll()).Previous);
    }

    private static (ApplyReport Report, FixApplyResult Row) Apply(BcdFixture backend, IChangeJournal journal, SystemProfile? profile = null)
    {
        var report = new ApplyService(new BackendRegistry([backend]), journal, null)
            .Apply(profile ?? new SystemProfile(), [new BcdTimersResetFix()], UserGoal.LowLatency, sessionId: "fixture");
        return (report, Assert.Single(report.Results));
    }

    private sealed class BcdFixture : IStateBackend
    {
        public ChangeType Type => ChangeType.Bcd;
        public StateValue Current { get; set; } = StateValue.Str("Yes");
        public int Reads { get; private set; }
        public int Writes { get; private set; }
        public int FailReadAt { get; init; }
        public bool FailWrite { get; init; }
        public bool FailDeleteAfterChange { get; init; }
        public bool IgnoreWrite { get; init; }

        public StateValue Read(string target)
        {
            if (++Reads == FailReadAt)
                throw new BcdBackendFailureException(BcdFailureReason.SnapshotUnrecognized, 0);
            return target == Clock ? Current : StateValue.Missing;
        }

        public void Write(string target, StateValue value)
        {
            Writes++;
            Assert.Equal(Clock, target);
            if (FailWrite) BcdProcess.RequireSuccess(new ProcessResult(1, Private, Private));
            if (!IgnoreWrite) Current = value;
            if (FailDeleteAfterChange && value == StateValue.Missing)
                BcdProcess.RequireSuccess(new ProcessResult(1, Private, Private));
        }
    }

    private sealed class FailedIntentJournal : IChangeJournal
    {
        private readonly InMemoryChangeJournal _journal = new();
        public StateValue? GetActiveOriginal(ChangeType type, string target) => _journal.GetActiveOriginal(type, target);
        public long Append(ChangeRecord record) => throw new IOException(Private);
        public void Remove(long recordId) => _journal.Remove(recordId);
        public void MarkRolledBack(long recordId, DateTimeOffset at) => _journal.MarkRolledBack(recordId, at);
        public IReadOnlyList<ChangeRecord> GetAll() => _journal.GetAll();
        public void SaveSession(SessionInfo session) => _journal.SaveSession(session);
        public IReadOnlyList<SessionInfo> GetSessions() => _journal.GetSessions();
    }
}
