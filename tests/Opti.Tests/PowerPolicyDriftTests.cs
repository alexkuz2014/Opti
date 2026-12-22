using Opti.Core.Fixes;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class PowerPolicyDriftTests
{
    private static readonly string Target = Targets.Reg(PowerThrottlingOffFix.Key, "PowerThrottlingOff");
    private static readonly string Full = Target.Replace("HKLM", "HKEY_LOCAL_MACHINE");
    private static readonly StateValue Off = StateValue.DWord(1);
    private static readonly StateValue ExplicitZero = StateValue.DWord(0);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void KnownResetIsForReviewOnly_EvenIfItemIsSuppliedDirectly(bool missing)
    {
        var f = new Fixture();
        var row = f.Record(Target);
        var current = missing ? StateValue.Missing : ExplicitZero;
        f.State.Seed(Target, current);
        Assert.Empty(f.Drift.Check());
        Assert.Equal(1, f.Drift.PowerPolicyReviewCount);
        Assert.Equal(0, f.Drift.UnreadableCount);

        Assert.Equal(0, f.Drift.Restore([new DriftItem(row, current)]));
        Assert.Equal(1, f.Reads);
        Assert.Empty(f.State.Writes);
        Assert.Single(f.Journal.GetAll());
        var rollback = f.Rollback.RollbackRecords([row]);
        Assert.Single(rollback.SkippedChangedExternally);
        Assert.Empty(f.State.Writes);
        Assert.Equal(current, f.State.Read(Target));
        Assert.False(row.RolledBack);
    }

    [Theory]
    [InlineData("denied")]
    [InlineData("string")]
    [InlineData("other-number")]
    [InlineData("wrong-type")]
    [InlineData("malformed-absence")]
    [InlineData("invalid-ledger")]
    public void UnknownIsNotAConfirmedPowerResetOrAnAction(string fault)
    {
        var f = new Fixture { Denied = fault == "denied" };
        var current = fault switch
        {
            "string" => StateValue.Str("0"),
            "other-number" => StateValue.DWord(2),
            "wrong-type" => new StateValue(true, "QWord", "0"),
            "malformed-absence" => new StateValue(false, "DWord", "0"),
            _ => ExplicitZero,
        };
        var row = f.Record(Target, after: fault == "invalid-ledger" ? StateValue.Str("1") : Off);
        f.State.Seed(Target, current);
        Assert.Empty(f.Drift.Check());
        Assert.Equal(0, f.Drift.PowerPolicyReviewCount);
        Assert.Equal(1, f.Drift.UnreadableCount);
        Assert.Equal(0, f.Drift.Restore([new DriftItem(row, current)]));
        Assert.Empty(f.State.Writes);
        Assert.Single(f.Journal.GetAll());
    }

    [Fact]
    public void OnlyLatestActivePolicyCountsAcrossRegistryAliasesAndLegacyNames()
    {
        var f = new Fixture();
        f.Record(Target);
        var alias = Full.ToLowerInvariant();
        var latest = f.Record(alias, fix: "legacy");
        f.State.Seed(alias, ExplicitZero);
        Assert.Empty(f.Drift.Check());
        Assert.Equal(1, f.Reads);
        Assert.Equal(1, f.Drift.PowerPolicyReviewCount);
        Assert.Equal(0, f.Drift.Restore([new DriftItem(latest, ExplicitZero)]));
        Assert.Empty(f.State.Writes);

        f.Journal.MarkRolledBack(latest.Id, DateTimeOffset.UtcNow);
        f.State.Seed(Target, Off);
        Assert.Empty(f.Drift.Check());
        Assert.Equal(0, f.Drift.PowerPolicyReviewCount);
        Assert.Equal(0, f.Drift.UnreadableCount);
        f.Denied = true;
        Assert.Empty(f.Drift.Check());
        Assert.Equal(1, f.Drift.UnreadableCount);
        f.Denied = false;
        f.State.Seed(Target, ExplicitZero);
        Assert.Empty(f.Drift.Check());
        Assert.Equal(1, f.Drift.PowerPolicyReviewCount);
        Assert.Equal(0, f.Drift.UnreadableCount);
    }

    [Fact]
    public void MixedBatchRestoresOnlyUnrelatedSettings_NoNameOrPrefixMatching()
    {
        var f = new Fixture();
        var policy = f.Record(Target);
        f.State.Seed(Target, ExplicitZero);
        string[] unrelated = [Target + "Backup", Target.Replace("HKLM", "HKCU"), "other|PowerThrottlingOff"];
        foreach (var key in unrelated) f.Record(key, fix: "other");

        var actionable = f.Drift.Check();
        Assert.Equal(1, f.Drift.PowerPolicyReviewCount);
        Assert.Equal(0, f.Drift.UnreadableCount);
        Assert.Equal(unrelated, actionable.Select(d => d.Record.Target));
        Assert.Equal(unrelated.Length, f.Drift.Restore(actionable.Append(new DriftItem(policy, ExplicitZero))));
        Assert.Equal(unrelated, f.State.Writes.Select(w => w.Target));
        Assert.Equal(ExplicitZero, f.State.Read(Target));
        Assert.Single(f.Journal.GetAll(), r => r.Target == Target);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnchangedAppliedPolicyCanStillBeUndoneInHistory(bool legacyExplicitZero)
    {
        var f = new Fixture();
        var original = legacyExplicitZero ? ExplicitZero : StateValue.Missing;
        var owner = f.Record(Target, original: original);
        f.State.Seed(Target, Off);
        Assert.Empty(f.Drift.Check());
        Assert.Equal(0, f.Drift.PowerPolicyReviewCount);
        Assert.Equal(0, f.Drift.UnreadableCount);
        var report = f.Rollback.RollbackSession(owner.SessionId);
        Assert.Empty(report.Errors);
        Assert.Single(report.Restored);
        Assert.Equal(original, Assert.Single(f.State.Writes).Value);
        Assert.True(owner.RolledBack);
        Assert.Empty(f.Drift.Check());
        Assert.Equal(0, f.Drift.PowerPolicyReviewCount);
    }

    private sealed class Fixture : IStateBackend
    {
        public ChangeType Type => ChangeType.Registry;
        public InMemoryBackend State { get; } = new(ChangeType.Registry);
        public InMemoryChangeJournal Journal { get; } = new();
        public DriftService Drift { get; }
        public RollbackService Rollback { get; }
        public int Reads { get; private set; }
        public bool Denied { get; set; }

        public Fixture()
        {
            var backends = new BackendRegistry([this]);
            Drift = new DriftService(backends, Journal);
            Rollback = new RollbackService(backends, Journal);
        }

        public ChangeRecord Record(string key, string fix = FixIds.PowerThrottlingOff,
            StateValue? original = null, StateValue? after = null)
        {
            var row = new ChangeRecord
            {
                SessionId = "session", FixId = fix, Type = Type, Target = key,
                Before = original ?? StateValue.Missing, Previous = original ?? StateValue.Missing, After = after ?? Off,
            };
            Journal.Append(row);
            return row;
        }

        public StateValue Read(string target)
        {
            Reads++;
            return Denied ? throw new UnauthorizedAccessException() : State.Read(target);
        }

        public void Write(string target, StateValue value) => State.Write(target, value);
    }
}
