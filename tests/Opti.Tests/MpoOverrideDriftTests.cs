using Opti.Core.Fixes;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class MpoOverrideDriftTests
{
    private static readonly string Key = Targets.Reg(MpoResetFix.Key, "OverlayTestMode");
    private static readonly string Full = Key.Replace("HKLM", "HKEY_LOCAL_MACHINE");
    private static readonly StateValue Five = StateValue.DWord(5);

    [Theory]
    [InlineData(0u, false)]
    [InlineData(5u, false)]
    [InlineData(7u, true)]
    [InlineData(uint.MaxValue, true)]
    public void ExplicitOverrideIsReviewOnly_EvenWhenSubmittedDirectly(uint number, bool legacy)
    {
        var f = new Fixture { Live = StateValue.DWord(number) };
        var row = f.Record(legacy ? Full : Key, previous: legacy ? null : Five);
        var supplied = new DriftItem(row, f.Live);
        Assert.Equal(0, f.Drift.Restore([supplied]));
        Assert.Empty(f.Reads);

        Assert.Empty(f.Drift.Check());
        Assert.Equal(1, f.Drift.MpoReviewCount);
        Assert.Equal(0, f.Drift.UnreadableCount);
        Assert.Equal(0, f.Drift.Restore([supplied]));
        Assert.Equal(row.Target, Assert.Single(f.Reads));
        f.Untouched(row);
    }

    [Theory]
    [InlineData("denied")]
    [InlineData("null")]
    [InlineData("string")]
    [InlineData("qword")]
    [InlineData("empty")]
    [InlineData("noncanonical")]
    [InlineData("overflow")]
    [InlineData("incomplete")]
    public void UnknownReadingIsNotProofOfEitherAbsenceOrAnOverride(string fault)
    {
        var f = new Fixture { Denied = fault == "denied" };
        var row = f.Record(Key, previous: Five);
        f.Live = fault switch
        {
            "null" => null!,
            "string" => StateValue.Str("5"),
            "qword" => new StateValue(true, "QWord", "5"),
            "empty" => new StateValue(true, "DWord"),
            "noncanonical" => new StateValue(true, "DWord", "05"),
            "overflow" => new StateValue(true, "DWord", "4294967296"),
            "incomplete" => new StateValue(false, "DWord", "5"),
            _ => StateValue.Missing,
        };
        Assert.Empty(f.Drift.Check());
        Assert.Equal(0, f.Drift.MpoReviewCount);
        Assert.Equal(1, f.Drift.UnreadableCount);
        Assert.Equal(0, f.Drift.Restore([new DriftItem(row, Five)]));
        Assert.Single(f.Reads);
        f.Untouched(row);
    }

    [Theory]
    [InlineData("other-owner")]
    [InlineData("other-before")]
    [InlineData("other-previous")]
    [InlineData("missing-previous")]
    [InlineData("ambiguous-parent")]
    [InlineData("wrong-after")]
    public void OnlyTheProvenCatalogResetMayBeClassified(string fault)
    {
        var f = new Fixture();
        var row = f.Record(Full.ToLowerInvariant(),
            fix: fault == "other-owner" ? "legacy" : FixIds.MpoReset,
            before: fault == "other-before" ? StateValue.DWord(7) : Five,
            previous: fault == "other-previous" ? StateValue.Str("5")
                : fault == "missing-previous" ? StateValue.Missing : null,
            parent: fault == "ambiguous-parent" ? 17 : null,
            after: fault == "wrong-after" ? StateValue.DWord(0) : StateValue.Missing);
        Assert.Empty(f.Drift.Check());
        Assert.Equal(0, f.Drift.MpoReviewCount);
        Assert.Equal(1, f.Drift.UnreadableCount);
        Assert.Equal(0, f.Drift.Restore([new DriftItem(row, f.Live)]));
        Assert.Empty(f.Reads);
        f.Untouched(row);
    }

    [Fact]
    public void AliasAndCaseShareOneActiveTarget_AbsenceClearsReview()
    {
        var f = new Fixture();
        var older = f.Record(Key);
        var latest = f.Record(Full.ToLowerInvariant(), previous: Five);
        Assert.Empty(f.Drift.Check());
        Assert.Equal(1, f.Drift.MpoReviewCount);
        Assert.Equal(latest.Target, Assert.Single(f.Reads));
        f.Journal.MarkRolledBack(latest.Id, DateTimeOffset.UtcNow);
        f.Live = StateValue.Missing;
        Assert.Empty(f.Drift.Check());
        Assert.Equal(0, f.Drift.MpoReviewCount);
        Assert.Equal(0, f.Drift.UnreadableCount);
        Assert.Equal(older.Target, f.Reads.Last());
        f.Journal.MarkRolledBack(older.Id, DateTimeOffset.UtcNow);
        f.Live = Five;
        Assert.Empty(f.Drift.Check());
        Assert.Equal(0, f.Drift.MpoReviewCount);
        Assert.Equal(2, f.Reads.Count);
        Assert.Equal(0, f.Writes);
    }

    [Fact]
    public void OnlyTheExactMachineOverrideIsExcluded()
    {
        var f = new Fixture();
        f.Record(Key);
        string[] others = [Key + "Backup", Key.Replace("HKLM", "HKCU"), Targets.Reg("other", "OverlayTestMode")];
        foreach (var target in others) f.Record(target, fix: "other");
        Assert.Equal(others, f.Drift.Check().Select(d => d.Record.Target));
        Assert.Equal(1, f.Drift.MpoReviewCount);
        Assert.Equal(0, f.Drift.UnreadableCount);
        Assert.Equal(0, f.Writes);
    }

    private sealed class Fixture : IStateBackend
    {
        public ChangeType Type => ChangeType.Registry;
        public InMemoryChangeJournal Journal { get; } = new();
        public DriftService Drift { get; }
        public List<string> Reads { get; } = [];
        public int Writes { get; private set; }
        public bool Denied { get; init; }
        public StateValue Live { get; set; } = Five;

        public Fixture() => Drift = new DriftService(new BackendRegistry([this]), Journal);

        public ChangeRecord Record(string target, string fix = FixIds.MpoReset, StateValue? before = null,
            StateValue? previous = null, long? parent = null, StateValue? after = null)
        {
            var row = new ChangeRecord
            {
                SessionId = "test", Type = Type, FixId = fix, Target = target, ParentId = parent,
                Before = before ?? Five, Previous = previous, After = after ?? StateValue.Missing,
            };
            Journal.Append(row);
            return row;
        }

        public StateValue Read(string target)
        {
            Reads.Add(target);
            return Denied ? throw new UnauthorizedAccessException() : Live;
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
