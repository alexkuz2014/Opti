using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class TaskViewPreferenceDriftTests : IStateBackend
{
    private static readonly Tweak TaskView = TweakCatalog.Find("NO_TASKVIEW_BUTTON")!;
    private static string Address(Tweak tweak) => Targets.Reg(tweak.Values.Single().Key, tweak.Values.Single().Name);
    private static readonly string Target = Address(TaskView);
    private static readonly string Alias = Target.Replace("HKCU", "HKEY_CURRENT_USER").ToUpperInvariant();
    private static readonly StateValue Hidden = StateValue.DWord(0), Shown = StateValue.DWord(1);

    private readonly InMemoryBackend _registry = new(ChangeType.Registry);
    private readonly InMemoryChangeJournal _journal = new();
    private readonly DriftService _drift;
    private readonly List<string> _reads = [];
    private bool _denied;

    public TaskViewPreferenceDriftTests() => _drift = new DriftService(new BackendRegistry([this]), _journal);

    ChangeType IStateBackend.Type => ChangeType.Registry;
    StateValue IStateBackend.Read(string target)
    {
        _reads.Add(target);
        return _denied ? throw new UnauthorizedAccessException() : _registry.Read(target);
    }

    void IStateBackend.Write(string target, StateValue value) => _registry.Write(target, value);

    private ChangeRecord Record(string target, string? fix = null, StateValue? before = null,
        StateValue? after = null, StateValue? previous = null, long? parent = null)
    {
        var row = new ChangeRecord
        {
            SessionId = TweakService.SessionId, Type = ChangeType.Registry, Target = target, FixId = fix ?? TaskView.FixId,
            Before = before ?? Shown, Previous = previous, ParentId = parent, After = after ?? Hidden,
        };
        _journal.Append(row);
        return row;
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(null, 1)]
    public void ExactUserPreferenceIsNeverOverwrittenEvenIfSuppliedDirectly(int? number, int review)
    {
        var row = Record(Alias, before: StateValue.Missing, previous: StateValue.Missing);
        var live = number is int n ? StateValue.DWord((uint)n) : StateValue.Missing;
        _registry.Seed(Alias, live);
        var supplied = new DriftItem(row, live);
        Assert.Equal(0, _drift.Restore([supplied]));
        Assert.Empty(_reads);

        Assert.Empty(_drift.Check());
        Assert.Equal(review, _drift.TaskViewReviewCount);
        Assert.Equal(0, _drift.UnreadableCount);
        Assert.Equal(0, _drift.Restore([supplied]));
        Assert.Equal(Alias, Assert.Single(_reads));
        Assert.Empty(_registry.Writes);
        Assert.Equal(live, _registry.Read(Alias));
        Assert.Same(row, Assert.Single(_journal.GetAll()));
        Assert.False(row.RolledBack);
    }

    [Theory]
    [InlineData("denied")]
    [InlineData("string")]
    [InlineData("non-binary")]
    [InlineData("incomplete")]
    [InlineData("unknown-owner")]
    [InlineData("unknown-prior")]
    [InlineData("wrong-after")]
    [InlineData("no-previous")]
    [InlineData("contradiction")]
    public void UnsupportedEvidenceIsNeitherHealthyNorConfirmedDrift(string fault)
    {
        _denied = fault == "denied";
        var row = Record(Target, fix: fault == "unknown-owner" ? "other" : TaskView.FixId,
            before: fault == "unknown-prior" ? StateValue.Str("1") : Shown,
            after: fault == "wrong-after" ? StateValue.Str("0") : Hidden,
            previous: fault == "contradiction" ? StateValue.Missing : null,
            parent: fault == "no-previous" ? 17 : null);
        var live = fault switch
        {
            "string" => StateValue.Str("0"),
            "non-binary" => StateValue.DWord(2),
            "incomplete" => new StateValue(false, "DWord"),
            _ => Shown,
        };
        _registry.Seed(Target, live);
        Assert.Empty(_drift.Check());
        Assert.Equal(1, _drift.UnreadableCount);
        Assert.Equal(0, _drift.TaskViewReviewCount);
        Assert.Equal(0, _drift.Restore([new DriftItem(row, live)]));
        Assert.Empty(_registry.Writes);
        Assert.Same(row, Assert.Single(_journal.GetAll()));
    }

    [Fact]
    public void LatestAliasAndMinimizeKeepTheirOwnTypesAndCounters()
    {
        var older = Record(Target);
        var latest = Record(Alias);
        var animation = TweakCatalog.Find("INSTANT_MINIMIZE")!;
        var key = Address(animation);
        Record(key, animation.FixId, StateValue.Str("1"), StateValue.Str("0"));
        _registry.Seed(Alias, Shown);
        _registry.Seed(key, StateValue.Str("0"));
        Assert.Empty(_drift.Check());
        Assert.Equal(new[] { Alias, key }, _reads);
        Assert.Equal(1, _drift.TaskViewReviewCount);
        Assert.Equal(0, _drift.MinimizeReviewCount);
        Assert.Equal(0, _drift.UnreadableCount);

        _journal.MarkRolledBack(latest.Id, DateTimeOffset.UtcNow);
        _registry.Seed(Target, Hidden);
        _registry.Seed(key, StateValue.Str("1"));
        Assert.Empty(_drift.Check());
        Assert.Equal(0, _drift.TaskViewReviewCount);
        Assert.Equal(1, _drift.MinimizeReviewCount);
        Assert.Equal(0, _drift.UnreadableCount);
        _journal.MarkRolledBack(older.Id, DateTimeOffset.UtcNow);
        _registry.Seed(Target, Shown);
        _registry.Seed(key, Hidden);
        Assert.Empty(_drift.Check());
        Assert.Equal(0, _drift.TaskViewReviewCount);
        Assert.Equal(0, _drift.MinimizeReviewCount);
        Assert.Equal(1, _drift.UnreadableCount);
        Assert.Empty(_registry.Writes);
    }

    [Fact]
    public void ANameOrPathPrefixDoesNotClaimOtherSettings()
    {
        string[] others = [Target + "Backup", Target.Replace("HKCU", "HKLM"), "other|ShowTaskViewButton"];
        foreach (var key in others) Record(key, "other");
        Assert.Equal(others, _drift.Check().Select(item => item.Record.Target));
        Assert.Equal(0, _drift.TaskViewReviewCount);
        Assert.Equal(0, _drift.UnreadableCount);
        Assert.Empty(_registry.Writes);
    }
}
