using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class MinimizePreferenceDriftTests
{
    private static readonly Tweak Animation = TweakCatalog.Find("INSTANT_MINIMIZE")!;
    private static readonly string Target = Targets.Reg(Animation.Values.Single().Key, Animation.Values.Single().Name);
    private static readonly string Alias = Target.Replace("HKCU", "HKEY_CURRENT_USER").ToLowerInvariant();
    private static readonly StateValue Zero = StateValue.Str("0"), One = StateValue.Str("1");

    [Theory]
    [InlineData("0", false, 0)]
    [InlineData("0", true, 0)]
    [InlineData("1", false, 1)]
    [InlineData("1", true, 1)]
    [InlineData(null, false, 1)]
    [InlineData(null, true, 1)]
    public void SettingIsReviewOnly_NotPermissionToReplayTheTweak(string? value, bool created, int review)
    {
        var f = new Fixture();
        var before = created ? StateValue.Missing : One;
        var row = f.Record(created ? Alias : Target, before: before, previous: before);
        var current = value is null ? StateValue.Missing : StateValue.Str(value);
        f.Registry.Seed(row.Target, current);
        var supplied = new DriftItem(row, current);
        Assert.Equal(0, f.Drift.Restore([supplied]));
        Assert.Empty(f.Reads);

        Assert.Empty(f.Drift.Check());
        Assert.Equal(review, f.Drift.MinimizeReviewCount);
        Assert.Equal(0, f.Drift.UnreadableCount);
        Assert.Equal(0, f.Drift.Restore([supplied]));
        Assert.Equal(row.Target, Assert.Single(f.Reads));
        Assert.Empty(f.Registry.Writes);
        Assert.Equal(current, f.Registry.Read(row.Target));
        Assert.Same(row, Assert.Single(f.Journal.GetAll()));
        Assert.False(row.RolledBack);
    }

    [Theory]
    [InlineData("denied")]
    [InlineData("dword")]
    [InlineData("incomplete")]
    [InlineData("other")]
    [InlineData("padded")]
    [InlineData("wrong-owner")]
    [InlineData("wrong-after")]
    [InlineData("prior-dword")]
    [InlineData("already-off")]
    [InlineData("no-previous")]
    [InlineData("conflict")]
    public void UnprovenEvidenceCannotBeClassifiedAsResetOrHealthy(string fault)
    {
        var f = new Fixture { Denied = fault == "denied" };
        var row = f.Record(Alias, fix: fault == "wrong-owner" ? "other" : Animation.FixId,
            before: fault == "prior-dword" ? StateValue.DWord(1) : fault == "already-off" ? Zero : One,
            after: fault == "wrong-after" ? StateValue.DWord(0) : Zero,
            previous: fault == "conflict" ? StateValue.Missing : null,
            parent: fault == "no-previous" ? 17 : null);
        var current = fault switch
        {
            "dword" => StateValue.DWord(0),
            "incomplete" => new StateValue(false, "String"),
            "other" => StateValue.Str("2"),
            "padded" => StateValue.Str("01"),
            _ => One,
        };
        f.Registry.Seed(Alias, current);
        Assert.Empty(f.Drift.Check());
        Assert.Equal(0, f.Drift.MinimizeReviewCount);
        Assert.Equal(1, f.Drift.UnreadableCount);
        Assert.Equal(0, f.Drift.Restore([new DriftItem(row, current)]));
        Assert.Empty(f.Registry.Writes);
        Assert.Same(row, Assert.Single(f.Journal.GetAll()));
        Assert.False(row.RolledBack);
    }

    [Fact]
    public void OnlyLatestActiveAliasCounts_IndependentlyOfTheMenuDelay()
    {
        var f = new Fixture();
        var older = f.Record(Target);
        var latest = f.Record(Alias);
        var menu = TweakCatalog.Find("FAST_MENUS")!;
        var key = Targets.Reg(menu.Values.Single().Key, menu.Values.Single().Name);
        f.Record(key, menu.FixId, StateValue.Str("400"), StateValue.Str("100"));
        f.Registry.Seed(Alias, One);
        f.Registry.Seed(Target, Zero);
        Assert.Empty(f.Drift.Check());
        Assert.Equal(new[] { Alias, key }, f.Reads);
        Assert.Equal(1, f.Drift.MinimizeReviewCount);
        Assert.Equal(1, f.Drift.MenuDelayReviewCount);
        Assert.Equal(0, f.Drift.UnreadableCount);

        f.Journal.MarkRolledBack(latest.Id, DateTimeOffset.UtcNow);
        Assert.Empty(f.Drift.Check());
        Assert.Equal(0, f.Drift.MinimizeReviewCount);
        Assert.Equal(1, f.Drift.MenuDelayReviewCount);
        f.Journal.MarkRolledBack(older.Id, DateTimeOffset.UtcNow);
        f.Registry.Seed(Target, One);
        f.Registry.Seed(key, StateValue.Str("80"));
        Assert.Empty(f.Drift.Check());
        Assert.Equal(0, f.Drift.MinimizeReviewCount);
        Assert.Equal(0, f.Drift.MenuDelayReviewCount);
        Assert.Empty(f.Registry.Writes);
    }

    [Fact]
    public void SimilarValueNamesAndOtherHivesDoNotMatch()
    {
        var f = new Fixture();
        string[] others = [Target + "Backup", Target.Replace("HKCU", "HKLM"), "other|MinAnimate"];
        foreach (var target in others) f.Record(target, "other");
        Assert.Equal(others, f.Drift.Check().Select(item => item.Record.Target));
        Assert.Equal(0, f.Drift.MinimizeReviewCount);
        Assert.Equal(0, f.Drift.UnreadableCount);
        Assert.Empty(f.Registry.Writes);
    }

    private sealed class Fixture : IStateBackend
    {
        public ChangeType Type => ChangeType.Registry;
        public InMemoryBackend Registry { get; } = new(ChangeType.Registry);
        public InMemoryChangeJournal Journal { get; } = new();
        public DriftService Drift { get; }
        public List<string> Reads { get; } = [];
        public bool Denied { get; init; }

        public Fixture() => Drift = new DriftService(new BackendRegistry([this]), Journal);

        public ChangeRecord Record(string target, string? fix = null, StateValue? before = null,
            StateValue? after = null, StateValue? previous = null, long? parent = null)
        {
            var row = new ChangeRecord
            {
                SessionId = TweakService.SessionId, Type = Type, Target = target, FixId = fix ?? Animation.FixId,
                Before = before ?? One, Previous = previous, ParentId = parent, After = after ?? Zero,
            };
            Journal.Append(row);
            return row;
        }

        public StateValue Read(string target)
        {
            Reads.Add(target);
            return Denied ? throw new UnauthorizedAccessException() : Registry.Read(target);
        }

        public void Write(string target, StateValue value) => Registry.Write(target, value);
    }
}
