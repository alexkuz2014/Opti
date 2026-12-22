using Opti.Core.Fixes;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class AccessibilityShortcutDriftTests : IStateBackend
{
    private static readonly string Sticky = Targets.Reg(AccessibilityHotkeysOffFix.StickyKey, "Flags");
    private static readonly string Filter = Targets.Reg(AccessibilityHotkeysOffFix.FilterKey, "Flags");
    private static string Alias(string target) => target.Replace("HKCU", "HKEY_CURRENT_USER").ToLowerInvariant();
    private readonly InMemoryBackend _live = new(ChangeType.Registry);
    private readonly InMemoryChangeJournal _journal = new();
    private readonly List<string> _reads = [], _attempts = [];
    private readonly DriftService _drift;
    private string? _denied;

    public AccessibilityShortcutDriftTests() => _drift = new DriftService(new BackendRegistry([this]), _journal);

    ChangeType IStateBackend.Type => ChangeType.Registry;
    StateValue IStateBackend.Read(string target)
    {
        _reads.Add(target);
        return target == _denied ? throw new UnauthorizedAccessException() : _live.Read(target);
    }
    void IStateBackend.Write(string target, StateValue value) => _attempts.Add(target);

    private ChangeRecord Record(string target, string owner = FixIds.AccessibilityHotkeysOff,
        StateValue? before = null, StateValue? after = null, StateValue? previous = null, long? parent = null)
    {
        var filter = target.Contains("Keyboard Response", StringComparison.OrdinalIgnoreCase);
        var row = new ChangeRecord
        {
            SessionId = "fixture", Type = ChangeType.Registry, FixId = owner, Target = target,
            Before = before ?? StateValue.Str(filter ? "126" : "510"), Previous = previous, ParentId = parent,
            After = after ?? StateValue.Str(filter ? "122" : "506"),
        };
        _journal.Append(row);
        return row;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void StableThirdValueCannotBeReplayedEvenFromASuppliedSelection(bool filter, bool alias)
    {
        var key = filter ? Filter : Sticky;
        var row = Record(alias ? Alias(key) : key);
        var live = StateValue.Str(filter ? "127" : "511");
        _live.Seed(row.Target, live);

        Assert.Empty(_drift.Check());
        var selected = new DriftItem(row, live);
        Assert.Equal(0, _drift.Restore([selected]));
        Assert.Equal(new DriftRestoreResult(0, 0, 1), _drift.RestoreWithResult([selected]));
        Assert.Equal(row.Target, Assert.Single(_reads));
        Assert.Empty(_attempts);
        Assert.Same(row, Assert.Single(_journal.GetAll()));
        Assert.False(row.RolledBack);
    }

    [Theory]
    [InlineData("510", 1)]
    [InlineData("511", 1)]
    [InlineData("4", 1)]
    [InlineData("2147483647", 1)]
    [InlineData("506", 0)]
    [InlineData("507", 0)]
    [InlineData("0", 0)]
    [InlineData("1", 0)]
    public void OnlyTheShortcutBitMattersAndNoSiblingIsAssumed(string live, int review)
    {
        Record(Sticky, FixIds.AccessibilityHotkeysOff.ToLowerInvariant(), previous: StateValue.Str("510"));
        _live.Seed(Sticky, StateValue.Str(live));
        Assert.Empty(_drift.Check());
        Assert.Equal(review, _drift.AccessibilityHotkeysReviewCount);
        Assert.Equal(0, _drift.UnreadableCount);
        Assert.Equal(Sticky, Assert.Single(_reads));
    }

    [Fact]
    public void EachFlagHasItsOwnLatestActiveLayerAndCountsReset()
    {
        var older = Record(Sticky, "other", before: StateValue.Str("508"), after: StateValue.Str("510"));
        var top = Record(Alias(Sticky), before: older.Before, previous: older.After, parent: older.Id);
        var sibling = Record(Filter);
        _live.Seed(top.Target, StateValue.Str("511"));
        _live.Seed(Filter, StateValue.Str("126"));
        Assert.Empty(_drift.Check());
        Assert.Equal(2, _drift.AccessibilityHotkeysReviewCount);
        Assert.Equal(0, _drift.UnreadableCount);
        Assert.Equal(new[] { top.Target, Filter }, _reads);

        _journal.MarkRolledBack(sibling.Id, DateTimeOffset.UtcNow);
        _live.Seed(top.Target, StateValue.Str("507"));
        _reads.Clear();
        Assert.Empty(_drift.Check());
        Assert.Equal(0, _drift.AccessibilityHotkeysReviewCount);
        Assert.Equal(0, _drift.UnreadableCount);
        Assert.Equal(top.Target, Assert.Single(_reads));
    }

    [Theory]
    [InlineData("denied")]
    [InlineData("absent")]
    [InlineData("dword")]
    [InlineData("0506")]
    [InlineData("510 ")]
    [InlineData(" 510")]
    [InlineData("+510")]
    [InlineData("-1")]
    [InlineData("2147483648")]
    [InlineData("510\0")]
    [InlineData("")]
    public void UnknownCurrentDataDoesNotEraseIndependentEvidence(string value)
    {
        var first = Record(Sticky);
        Record(Filter);
        if (value == "denied") _denied = Sticky;
        var live = value switch
        {
            "absent" => StateValue.Missing,
            "dword" => StateValue.DWord(510),
            _ => StateValue.Str(value),
        };
        _live.Seed(Sticky, live);
        _live.Seed(Filter, StateValue.Str("127"));
        Assert.Empty(_drift.Check());
        Assert.Equal(1, _drift.UnreadableCount);
        Assert.Equal(1, _drift.AccessibilityHotkeysReviewCount);
        Assert.Equal(0, _drift.Restore([new DriftItem(first, live)]));
        Assert.Equal(new[] { Sticky, Filter }, _reads);
        Assert.Empty(_attempts);
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("address")]
    [InlineData("format")]
    [InlineData("earlier-type")]
    [InlineData("later-type")]
    [InlineData("extra-change")]
    [InlineData("unchanged")]
    [InlineData("initially-active")]
    [InlineData("conflict")]
    [InlineData("no-previous")]
    public void UnsupportedHistoryIsNotReadOrRestored(string fault)
    {
        var row = Record(fault == "address" ? Sticky + "Other" : Alias(Sticky),
            owner: fault == "owner" ? "other" : FixIds.AccessibilityHotkeysOff,
            before: fault switch
            {
                "format" => StateValue.Str("0510"),
                "conflict" => StateValue.Str("126"),
                "earlier-type" => StateValue.DWord(510),
                "unchanged" => StateValue.Str("506"),
                "initially-active" => StateValue.Str("511"),
                _ => StateValue.Str("510"),
            },
            after: fault switch
            {
                "later-type" => StateValue.DWord(506),
                "extra-change" => StateValue.Str("504"),
                "initially-active" => StateValue.Str("507"),
                _ => StateValue.Str("506"),
            },
            previous: fault == "conflict" ? StateValue.Str("510") : null,
            parent: fault == "no-previous" ? 42 : null);
        _live.Seed(row.Target, StateValue.Str("510"));
        Assert.Empty(_drift.Check());
        Assert.Equal(1, _drift.UnreadableCount);
        Assert.Equal(0, _drift.AccessibilityHotkeysReviewCount);
        Assert.Equal(0, _drift.Restore([new DriftItem(row, StateValue.Str("510"))]));
        Assert.Empty(_reads);
        Assert.Empty(_attempts);
        Assert.Same(row, Assert.Single(_journal.GetAll()));
    }

    [Fact]
    public void OtherOwnersAtNearbyAddressesAreUnchanged()
    {
        var row = Record(Sticky + "Other", "other");
        _live.Seed(row.Target, StateValue.Str("510"));
        Assert.Same(row, Assert.Single(_drift.Check()).Record);
        Assert.Equal(0, _drift.AccessibilityHotkeysReviewCount);
        Assert.Equal(0, _drift.UnreadableCount);
        Assert.Empty(_attempts);
    }
}
