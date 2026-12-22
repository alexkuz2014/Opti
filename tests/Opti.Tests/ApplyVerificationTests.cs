using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public class ApplyVerificationTests
{
    private const ChangeType Type = ChangeType.Registry;
    private static readonly StateValue On = StateValue.DWord(1);
    private static readonly StateValue Manual = StateValue.DWord(7);

    private static ApplyReport Run(IStateBackend backend, IChangeJournal journal, Action<ChangeContext> apply,
        bool reboot = false, IRestorePointService? restore = null) =>
        new ApplyService(new BackendRegistry([backend]), journal, restore)
            .Apply(new SystemProfile(), [new TestFix(apply, reboot)], UserGoal.MaxFps);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void MixedVerification_DoesNotClaimSuccessOrRepeatWrites(bool reboot, bool readThrows)
    {
        var journal = new InMemoryChangeJournal();
        var backend = new ProbeBackend();
        int attempts = 0;
        backend.WriteAction = (key, value) =>
        {
            attempts++;
            if (key == "confirmed" || readThrows) backend.State.Write(key, value);
            if (key == "delayed" && readThrows) backend.ReadBlocked = true;
        };
        var report = Run(backend, journal, ctx =>
        {
            ctx.Set(Type, "confirmed", On);
            ctx.Set(Type, "delayed", On);
        }, reboot);

        var result = Assert.Single(report.Results);
        Assert.Equal(FixOutcome.Unverified, result.Outcome);
        Assert.Equal(2, attempts);
        Assert.Equal(2, result.Changes.Count);
        Assert.Equal("delayed", Assert.Single(result.Unverified).Target);
        Assert.Contains("1 из 2", result.Error);
        Assert.Null(result.Compensation);
        Assert.Equal(reboot, report.RebootRequired);
        Assert.All(journal.GetAll(), r => Assert.False(r.RolledBack));
        Assert.Contains("1 из 2", Assert.Single(journal.GetSessions()).Notes);

        // После перезагрузки запись видна: у журнала остались данные для настоящего отката.
        backend.ReadBlocked = false;
        backend.WriteAction = null;
        backend.State.Seed("delayed", On);
        var rollback = new RollbackService(new BackendRegistry([backend]), journal).RollbackAll();
        Assert.Equal(2, rollback.Restored.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedFix_ReportsOnlyUnresolvedChanges_AndPreservesCompensationEvidence(bool external)
    {
        var dir = Directory.CreateTempSubdirectory("opti-partial-");
        try
        {
            using var journal = new SqliteChangeJournal(Path.Combine(dir.FullName, "journal.db"));
            var backend = new InMemoryBackend(Type);
            var report = Run(backend, journal, ctx =>
            {
                ctx.Set(Type, "first", On);
                ctx.Set(Type, "second", On);
                if (external) backend.Seed("second", Manual);
                else backend.FailWriteWhen = t => t == "second";
                throw new IOException("third failed");
            }, reboot: true);

            var result = Assert.Single(report.Results);
            Assert.Equal(FixOutcome.Failed, result.Outcome);
            Assert.True(result.CompensationIncomplete);
            Assert.True(report.RebootRequired);
            Assert.Contains("third failed", result.Error);
            Assert.Contains("second", result.Error);
            var partial = Assert.IsType<RollbackReport>(result.Compensation);
            Assert.Equal("first", Assert.Single(partial.Restored).Target);
            var remaining = Assert.Single(result.Changes);
            Assert.Equal("second", remaining.Target);
            Assert.Equal(remaining.Id, Assert.Single(journal.GetAll(), r => !r.RolledBack).Id);
            Assert.Equal(StateValue.Missing, backend.Read("first"));
            if (external)
            {
                Assert.Equal(remaining.Id, Assert.Single(partial.SkippedChangedExternally).Id);
                Assert.Equal(Manual, backend.Read("second"));
            }
            else
            {
                Assert.Single(partial.Errors);
                Assert.Equal(On, backend.Read("second"));
            }
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void WriteThrowsAfterChangingValue_CompensatesInsteadOfLosingTheRecord()
    {
        var journal = new InMemoryChangeJournal();
        var backend = new ProbeBackend();
        backend.WriteAction = (key, value) =>
        {
            backend.State.Write(key, value);
            if (value == On) throw new IOException("late error");
        };

        var report = Run(backend, journal, ctx => ctx.Set(Type, "target", On), reboot: true);
        var result = Assert.Single(report.Results);
        Assert.Equal(FixOutcome.Failed, result.Outcome);
        Assert.Contains("late error", result.Error);
        Assert.Empty(result.Changes);
        Assert.False(result.CompensationIncomplete);
        Assert.False(report.RebootRequired);
        Assert.Single(result.Compensation!.Restored);
        Assert.True(Assert.Single(journal.GetAll()).RolledBack);
        Assert.Equal(StateValue.Missing, backend.Read("target"));
    }

    [Theory]
    [InlineData("read")]
    [InlineData("changed")]
    [InlineData("remove")]
    [InlineData("journal")]
    public void AmbiguousFailure_KeepsOriginalAndRollbackErrors(string scenario)
    {
        var journal = new FaultJournal();
        var backend = new ProbeBackend();
        backend.WriteAction = (key, value) =>
        {
            if (scenario != "remove") backend.State.Seed(key, scenario == "changed" ? Manual : value);
            backend.ReadBlocked = scenario == "read";
            journal.BlockRead = scenario == "journal";
            throw new IOException("write fault");
        };
        var result = Assert.Single(Run(backend, journal, ctx => ctx.Set(Type, "target", On)).Results);
        Assert.Equal(FixOutcome.Failed, result.Outcome);
        Assert.True(result.CompensationIncomplete);
        Assert.Contains("write fault", result.Error);
        if (scenario != "changed") Assert.Contains(scenario + " fault", result.Error);
        var remaining = Assert.Single(result.Changes);
        Assert.Equal(StateValue.Missing, remaining.Previous);
        Assert.Equal(remaining.Id, Assert.Single(result.Unverified).Id);
        Assert.False(Assert.Single(journal.Inner.GetAll()).RolledBack);
        if (scenario == "changed") Assert.Equal(Manual, backend.State.Read("target"));
    }

    [Fact]
    public void WriteRejectedBeforeChange_RemovesOnlyTheConfirmedNoOp()
    {
        var journal = new InMemoryChangeJournal();
        var backend = new InMemoryBackend(Type) { FailWriteWhen = _ => true };
        var result = Assert.Single(Run(backend, journal, ctx => ctx.Set(Type, "target", On)).Results);
        Assert.Equal(FixOutcome.Failed, result.Outcome);
        Assert.Null(result.Compensation);
        Assert.Empty(journal.GetAll());
    }

    [Theory]
    [InlineData("empty", "не подтверждено")]
    [InlineData("throws", "provider failed")]
    [InlineData("ambiguous", "cannot verify")]
    [InlineData("wmi", "WMI unavailable")]
    public void RestorePointFailure_IsVisibleAndNeverRecordedAsACreatedPoint(string mode, string detail)
    {
        var journal = new InMemoryChangeJournal();
        IRestorePointService provider = mode == "wmi"
            ? new WindowsRestorePointService(() => throw new TimeoutException("WMI unavailable"), _ => 0)
            : new FaultRestore(mode);
        var report = Run(new InMemoryBackend(Type), journal, ctx => ctx.Set(Type, "target", On), restore: provider);

        Assert.Null(report.RestorePoint);
        Assert.Contains(detail, report.RestorePointWarning);
        var session = Assert.Single(journal.GetSessions());
        Assert.Null(session.RestorePoint);
        Assert.Contains(detail, session.Notes);
        Assert.Equal(FixOutcome.Applied, Assert.Single(report.Results).Outcome);
        Assert.Single(journal.GetAll());
    }

    private sealed class TestFix(Action<ChangeContext> apply, bool reboot) : FixBase
    {
        public override string Id => "TEST";
        public override string Title => Id;
        public override string Explanation => Id;
        public override FixCategory Category => FixCategory.Display;
        public override bool RequiresReboot => reboot;
        public override bool IsAlreadyApplied(SystemProfile p) => false;
        protected override void Execute(ChangeContext ctx) => apply(ctx);
    }

    private sealed class ProbeBackend : IStateBackend
    {
        public ChangeType Type => ChangeType.Registry;
        public InMemoryBackend State { get; } = new(ChangeType.Registry);
        public bool ReadBlocked { get; set; }
        public Action<string, StateValue>? WriteAction { get; set; }
        public StateValue Read(string target) => ReadBlocked ? throw new IOException("read fault") : State.Read(target);
        public void Write(string target, StateValue value) => (WriteAction ?? State.Write)(target, value);
    }

    private sealed class FaultJournal : IChangeJournal
    {
        public InMemoryChangeJournal Inner { get; } = new();
        public bool BlockRead { get; set; }
        public StateValue? GetActiveOriginal(ChangeType type, string target) => Inner.GetActiveOriginal(type, target);
        public long Append(ChangeRecord record) => Inner.Append(record);
        public void Remove(long recordId) => throw new IOException("remove fault");
        public void MarkRolledBack(long recordId, DateTimeOffset at) => Inner.MarkRolledBack(recordId, at);
        public IReadOnlyList<ChangeRecord> GetAll() => BlockRead ? throw new IOException("journal fault") : Inner.GetAll();
        public void SaveSession(SessionInfo session) => Inner.SaveSession(session);
        public IReadOnlyList<SessionInfo> GetSessions() => Inner.GetSessions();
    }

    private sealed class FaultRestore(string mode) : IRestorePointService
    {
        public string? TryCreate(string description, out string? error)
        {
            if (mode == "throws") throw new IOException("provider failed");
            error = mode == "ambiguous" ? "cannot verify" : null;
            return mode == "empty" ? null : description;
        }
    }
}
