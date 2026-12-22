using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class MenuDelayDriftTests
{
    private static readonly Tweak Menus = TweakCatalog.Find("FAST_MENUS")!;
    private static readonly string Target = Targets.Reg(Menus.Values.Single().Key, Menus.Values.Single().Name);
    private static readonly string Alias = Target.Replace("HKCU", "HKEY_CURRENT_USER").ToUpperInvariant();
    private static readonly StateValue Applied = StateValue.Str("100");

    [Theory]
    [InlineData("0", 0)]
    [InlineData("99", 0)]
    [InlineData("100", 0)]
    [InlineData("101", 1)]
    [InlineData("2147483647", 1)]
    [InlineData(null, 1)]
    public void FasterOrEquivalentIsNeutral_LongerOrRemovedIsOnlyForReview(string? delay, int review)
    {
        var f = new Fixture { Live = delay is null ? StateValue.Missing : StateValue.Str(delay) };
        var row = f.Record(Target, before: StateValue.Missing, previous: StateValue.Missing);
        var supplied = new DriftItem(row, f.Live);
        Assert.Equal(0, f.Drift.Restore([supplied]));
        Assert.Empty(f.Reads);

        Assert.Empty(f.Drift.Check());
        Assert.Equal(review, f.Drift.MenuDelayReviewCount);
        Assert.Equal(0, f.Drift.UnreadableCount);
        Assert.Equal(0, f.Drift.Restore([supplied]));
        Assert.Equal(Target, Assert.Single(f.Reads));
        f.Untouched(row);
    }

    [Theory]
    [InlineData("denied")]
    [InlineData("wrong-kind")]
    [InlineData("incomplete")]
    [InlineData("empty")]
    [InlineData("0100")]
    [InlineData("-1")]
    [InlineData("+100")]
    [InlineData("100 ")]
    [InlineData("2147483648")]
    public void InvalidLiveEvidenceCannotBeReplacedOrCountedAsAConfirmedChange(string value)
    {
        var f = new Fixture { Denied = value == "denied" };
        f.Live = value switch
        {
            "wrong-kind" => StateValue.DWord(100),
            "incomplete" => new StateValue(false, "String"),
            "empty" => new StateValue(true, "String"),
            _ => StateValue.Str(value),
        };
        f.Unknown(f.Record(Alias));
        Assert.Single(f.Reads);
    }

    [Theory]
    [InlineData("unknown-owner")]
    [InlineData("earlier-shorter")]
    [InlineData("earlier-equivalent")]
    [InlineData("wrong-kind")]
    [InlineData("contradictory")]
    [InlineData("unproven-parent")]
    [InlineData("wrong-after")]
    public void UnprovenHistoryCannotAuthorizeReplayOrReview(string fault)
    {
        var f = new Fixture();
        var before = fault switch
        {
            "earlier-shorter" => StateValue.Str("50"),
            "earlier-equivalent" => Applied,
            "wrong-kind" => StateValue.DWord(400),
            _ => StateValue.Str("400"),
        };
        var row = f.Record(Alias, before,
            previous: fault == "contradictory" ? StateValue.Missing : null,
            fix: fault == "unknown-owner" ? "legacy" : Menus.FixId,
            parent: fault == "unproven-parent" ? 17 : null,
            after: fault == "wrong-after" ? StateValue.DWord(100) : Applied);
        f.Unknown(row);
        Assert.Empty(f.Reads);
    }

    [Fact]
    public void LegacyAndCurrentAliasesAreOneSetting_OnlyTheLatestActiveRowCounts()
    {
        var f = new Fixture();
        var older = f.Record(Target);
        var latest = f.Record(Alias, StateValue.Str("101"), StateValue.Str("101"));
        Assert.Empty(f.Drift.Check());
        Assert.Equal(Alias, Assert.Single(f.Reads));
        Assert.Equal(1, f.Drift.MenuDelayReviewCount);
        f.Journal.MarkRolledBack(latest.Id, DateTimeOffset.UtcNow);
        f.Live = StateValue.Str("80");
        Assert.Empty(f.Drift.Check());
        Assert.Equal(0, f.Drift.MenuDelayReviewCount);
        Assert.Equal(0, f.Drift.UnreadableCount);
        Assert.Equal(Target, f.Reads.Last());
        f.Journal.MarkRolledBack(older.Id, DateTimeOffset.UtcNow);
        f.Live = StateValue.Missing;
        Assert.Empty(f.Drift.Check());
        Assert.Equal(0, f.Drift.MenuDelayReviewCount);
        Assert.Equal(2, f.Reads.Count);
        Assert.Equal(0, f.Writes);
    }

    [Fact]
    public void OtherHiveOrValueNameIsNotTheMenuDelayTarget()
    {
        var f = new Fixture();
        f.Record(Target);
        string[] other = [Target + "Backup", Target.Replace("HKCU", "HKLM"), "other|MenuShowDelay"];
        foreach (var target in other) f.Record(target, fix: "other");
        Assert.Equal(other, f.Drift.Check().Select(item => item.Record.Target));
        Assert.Equal(1, f.Drift.MenuDelayReviewCount);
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
        public StateValue Live { get; set; } = StateValue.Str("280");

        public Fixture() => Drift = new DriftService(new BackendRegistry([this]), Journal);

        public ChangeRecord Record(string target, StateValue? before = null, StateValue? previous = null,
            string? fix = null, long? parent = null, StateValue? after = null)
        {
            var row = new ChangeRecord
            {
                SessionId = TweakService.SessionId, Type = Type, Target = target, FixId = fix ?? Menus.FixId,
                Before = before ?? StateValue.Str("400"), Previous = previous, ParentId = parent, After = after ?? Applied,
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

        public void Unknown(ChangeRecord row)
        {
            Assert.Empty(Drift.Check());
            Assert.Equal(0, Drift.MenuDelayReviewCount);
            Assert.Equal(1, Drift.UnreadableCount);
            Assert.Equal(0, Drift.Restore([new DriftItem(row, Live)]));
            Untouched(row);
        }

        public void Untouched(ChangeRecord row)
        {
            Assert.Equal(0, Writes);
            Assert.Same(row, Assert.Single(Journal.GetAll()));
            Assert.False(row.RolledBack);
        }
    }
}
