using Opti.Core.Fixes;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class BootConfigDriftTests
{
    private static readonly StateValue Yes = StateValue.Str("Yes");
    private static readonly StateValue No = StateValue.Str("No");

    [Theory]
    [InlineData(FixIds.BcdTimersReset, "useplatformclock", "Yes", "No")]
    [InlineData(FixIds.BcdTimersReset, "useplatformtick", "Yes", "Yes")]
    [InlineData(FixIds.BcdBootLimitsReset, "onecpu", "Yes", "No")]
    [InlineData(FixIds.BcdBootLimitsReset, "numproc", "2", "4")]
    [InlineData(FixIds.BcdBootLimitsReset, "maxmem", "4096", "8192")]
    [InlineData(FixIds.BcdBootLimitsReset, "truncatememory", "0x100000000", "0x200000000")]
    public void ExplicitValueCanOnlyBeReviewed_EvenWithAnItemSuppliedDirectly(
        string fix, string element, string old, string live)
    {
        var f = new Fixture { Current = StateValue.Str(live) };
        var row = f.Record(fix, Targets.Bcd(element), StateValue.Str(old), previous: StateValue.Str(old));
        var item = new DriftItem(row, f.Current);
        Assert.Equal(0, f.Drift.Restore([item]));
        Assert.Equal(0, f.Reads);
        Assert.Empty(f.Drift.Check());
        Assert.Equal(1, f.Drift.BcdReviewCount);
        Assert.Equal(0, f.Drift.UnreadableCount);
        Assert.Equal(0, f.Drift.Restore([item]));
        Assert.Equal(1, f.Reads);
        f.Untouched(row);
    }

    [Theory]
    [InlineData("denied")]
    [InlineData("no-reading")]
    [InlineData("incomplete")]
    [InlineData("empty")]
    [InlineData("unrecognized-flag")]
    [InlineData("unrecognized-number")]
    [InlineData("wrong-kind")]
    public void IncompleteReadIsNeitherAbsenceNorConfirmedDifference(string fault)
    {
        var f = new Fixture { Denied = fault == "denied" };
        var row = fault == "unrecognized-number"
            ? f.Record(FixIds.BcdBootLimitsReset, Targets.Bcd("numproc"), StateValue.Str("2"))
            : f.Record();
        f.Current = fault switch
        {
            "no-reading" => null!,
            "incomplete" => new StateValue(false, "String"),
            "empty" => StateValue.Str(""),
            "unrecognized-flag" => StateValue.Str("?"),
            "unrecognized-number" => Yes,
            "wrong-kind" => StateValue.DWord(1),
            _ => StateValue.Missing,
        };
        Assert.Empty(f.Drift.Check());
        Assert.Equal(1, f.Drift.UnreadableCount);
        Assert.Equal(0, f.Drift.BcdReviewCount);
        Assert.Equal(0, f.Drift.Restore([new DriftItem(row, Yes)]));
        Assert.Equal(1, f.Reads);
        f.Untouched(row);
    }

    [Theory]
    [InlineData("unknown-setting")]
    [InlineData("wrong-fix")]
    [InlineData("unknown-fix")]
    [InlineData("no-prior")]
    [InlineData("missing-previous")]
    [InlineData("ambiguous-layer")]
    [InlineData("no-removal")]
    public void UnprovenOwnershipNeverQueriesOrChangesTheSetting(string fault)
    {
        var f = new Fixture { Current = No };
        var row = f.Record(
            fix: fault == "wrong-fix" ? FixIds.BcdBootLimitsReset : fault == "unknown-fix" ? "legacy" : FixIds.BcdTimersReset,
            target: fault == "unknown-setting" ? Targets.Bcd("other") : null,
            old: fault == "no-prior" ? StateValue.Missing : Yes,
            after: fault == "no-removal" ? Yes : StateValue.Missing,
            parent: fault == "ambiguous-layer" ? 17 : null,
            previous: fault == "missing-previous" ? StateValue.Missing : null);
        Assert.Empty(f.Drift.Check());
        Assert.Equal(1, f.Drift.UnreadableCount);
        Assert.Equal(0, f.Drift.BcdReviewCount);
        Assert.Equal(0, f.Drift.Restore([new DriftItem(row, No)]));
        Assert.Equal(0, f.Reads);
        f.Untouched(row);
    }

    [Fact]
    public void LatestActiveOnly_AndNoOldCountsAfterConfirmedAbsence()
    {
        var f = new Fixture { Current = Yes };
        var older = f.Record();
        var latest = f.Record(target: older.Target.ToUpperInvariant());
        Assert.Empty(f.Drift.Check());
        Assert.Equal(1, f.Reads);
        Assert.Equal(1, f.Drift.BcdReviewCount);
        f.Journal.MarkRolledBack(latest.Id, DateTimeOffset.UtcNow);
        f.Current = StateValue.Missing;
        Assert.Empty(f.Drift.Check());
        Assert.Equal(2, f.Reads);
        Assert.Equal(0, f.Drift.BcdReviewCount);
        Assert.Equal(0, f.Drift.UnreadableCount);
        f.Journal.MarkRolledBack(older.Id, DateTimeOffset.UtcNow);
        f.Current = Yes;
        Assert.Empty(f.Drift.Check());
        Assert.Equal(2, f.Reads);
        Assert.Equal(0, f.Drift.BcdReviewCount);
        Assert.Equal(0, f.Writes);
    }

    private sealed class Fixture : IStateBackend
    {
        public ChangeType Type => ChangeType.Bcd;
        public InMemoryChangeJournal Journal { get; } = new();
        public DriftService Drift { get; }
        public int Reads { get; private set; }
        public int Writes { get; private set; }
        public bool Denied { get; init; }
        public StateValue Current { get; set; } = StateValue.Missing;

        public Fixture() => Drift = new DriftService(new BackendRegistry([this]), Journal);

        public ChangeRecord Record(string fix = FixIds.BcdTimersReset, string? target = null,
            StateValue? old = null, StateValue? after = null, long? parent = null, StateValue? previous = null)
        {
            var row = new ChangeRecord
            {
                SessionId = "test", Type = Type, FixId = fix, Target = target ?? Targets.Bcd("useplatformclock"),
                Before = old ?? Yes, Previous = previous, ParentId = parent, After = after ?? StateValue.Missing,
            };
            Journal.Append(row);
            return row;
        }

        public StateValue Read(string target)
        {
            Reads++;
            return Denied ? throw new UnauthorizedAccessException() : Current;
        }

        public void Write(string target, StateValue value) => Writes++;

        public void Untouched(ChangeRecord row)
        {
            Assert.Equal(0, Writes);
            Assert.Same(row, Assert.Single(Journal.GetAll()));
            Assert.False(row.RolledBack);
        }
    }
}
