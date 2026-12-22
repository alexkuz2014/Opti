using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class ExplorerFullPathDriftTests : IStateBackend
{
    private static readonly Tweak Title = TweakCatalog.Find("EXPLORER_FULL_PATH")!;
    private static readonly string Key = Targets.Reg(Title.Values.Single().Key, Title.Values.Single().Name);
    private static readonly string Alias = Key.Replace("HKCU", "HKEY_CURRENT_USER").ToLowerInvariant();
    private static readonly StateValue Off = StateValue.DWord(0), On = StateValue.DWord(1);

    private readonly InMemoryBackend _flags = new(ChangeType.Registry);
    private readonly InMemoryChangeJournal _journal = new();
    private readonly List<string> _reads = [];
    private readonly DriftService _drift;
    private bool _denied;

    public ExplorerFullPathDriftTests() => _drift = new DriftService(new BackendRegistry([this]), _journal);
    ChangeType IStateBackend.Type => ChangeType.Registry;
    StateValue IStateBackend.Read(string key)
    {
        _reads.Add(key);
        return _denied ? throw new UnauthorizedAccessException() : _flags.Read(key);
    }
    void IStateBackend.Write(string key, StateValue value) => _flags.Write(key, value);

    private ChangeRecord Record(string key, string? owner = null, StateValue? before = null,
        StateValue? after = null, StateValue? previous = null, long? parent = null)
    {
        var row = new ChangeRecord
        {
            SessionId = TweakService.SessionId, Type = ChangeType.Registry, Target = key, FixId = owner ?? Title.FixId,
            Before = before ?? Off, Previous = previous, ParentId = parent, After = after ?? On,
        };
        _journal.Append(row);
        return row;
    }

    [Theory]
    [InlineData(1, false, 0)]
    [InlineData(1, true, 0)]
    [InlineData(0, false, 1)]
    [InlineData(0, true, 1)]
    [InlineData(null, false, 1)]
    [InlineData(null, true, 1)]
    public void GenericRestoreCannotReenableDisclosure(int? status, bool created, int review)
    {
        var prior = created ? StateValue.Missing : Off;
        var row = Record(created ? Alias : Key, before: prior, previous: prior);
        var live = status is int n ? StateValue.DWord((uint)n) : StateValue.Missing;
        _flags.Seed(row.Target, live);
        var supplied = new DriftItem(row, live);
        Assert.Equal(0, _drift.Restore([supplied]));
        Assert.Empty(_reads);

        Assert.Empty(_drift.Check());
        Assert.Equal(review, _drift.ExplorerFullPathReviewCount);
        Assert.Equal(0, _drift.UnreadableCount);
        Assert.Equal(0, _drift.Restore([supplied]));
        Assert.Equal(row.Target, Assert.Single(_reads));
        Assert.Empty(_flags.Writes);
        Assert.Equal(live, _flags.Read(row.Target));
        Assert.Same(row, Assert.Single(_journal.GetAll()));
        Assert.False(row.RolledBack);
    }

    [Theory]
    [InlineData("denied")]
    [InlineData("string")]
    [InlineData("other")]
    [InlineData("incomplete")]
    [InlineData("unknown-owner")]
    [InlineData("already-on")]
    [InlineData("invalid-after")]
    [InlineData("invalid-prior")]
    [InlineData("ambiguous-layer")]
    public void InvalidHistoryOrUnavailableReadCannotAuthorizeAWrite(string fault)
    {
        _denied = fault == "denied";
        var row = Record(Alias, owner: fault == "unknown-owner" ? "other" : Title.FixId,
            before: fault == "already-on" ? On : Off,
            after: fault == "invalid-after" ? StateValue.Str("1") : On,
            previous: fault == "invalid-prior" ? StateValue.Str("0") : null,
            parent: fault == "ambiguous-layer" ? 17 : null);
        var live = fault switch
        {
            "string" => StateValue.Str("1"),
            "other" => StateValue.DWord(2),
            "incomplete" => new StateValue(false, "DWord"),
            _ => Off,
        };
        _flags.Seed(Alias, live);
        Assert.Empty(_drift.Check());
        Assert.Equal(0, _drift.ExplorerFullPathReviewCount);
        Assert.Equal(1, _drift.UnreadableCount);
        Assert.Equal(0, _drift.Restore([new DriftItem(row, live)]));
        Assert.Empty(_flags.Writes);
        Assert.Same(row, Assert.Single(_journal.GetAll()));
        Assert.False(row.RolledBack);
    }

    [Fact]
    public void OnlyLatestActiveAliasCounts_AndQuickAccessHasItsOwnPolarity()
    {
        var older = Record(Key);
        var latest = Record(Alias);
        var quick = TweakCatalog.Find("NO_RECENT_IN_QUICK_ACCESS")!;
        var other = Targets.Reg(quick.Values[0].Key, quick.Values[0].Name);
        Record(other, quick.FixId, On, Off);
        _flags.Seed(Alias, Off);
        _flags.Seed(other, Off);
        Assert.Empty(_drift.Check());
        Assert.Equal(new[] { Alias, other }, _reads);
        Assert.Equal(1, _drift.ExplorerFullPathReviewCount);
        Assert.Equal(0, _drift.QuickAccessReviewCount);

        _journal.MarkRolledBack(latest.Id, DateTimeOffset.UtcNow);
        _flags.Seed(Key, On);
        _flags.Seed(other, On);
        Assert.Empty(_drift.Check());
        Assert.Equal(0, _drift.ExplorerFullPathReviewCount);
        Assert.Equal(1, _drift.QuickAccessReviewCount);
        _journal.MarkRolledBack(older.Id, DateTimeOffset.UtcNow);
        _flags.Seed(Key, Off);
        _reads.Clear();
        Assert.Empty(_drift.Check());
        Assert.Equal(other, Assert.Single(_reads));
        Assert.Equal(0, _drift.ExplorerFullPathReviewCount);
        Assert.Empty(_flags.Writes);
    }

    [Fact]
    public void MatchingTheNameAloneDoesNotReserveOtherSettings()
    {
        string[] others = [Key + "Backup", Key.Replace("HKCU", "HKLM"), "other|FullPath"];
        foreach (var key in others) Record(key, "other");
        Assert.Equal(others, _drift.Check().Select(item => item.Record.Target));
        Assert.Equal(0, _drift.ExplorerFullPathReviewCount);
        Assert.Equal(0, _drift.UnreadableCount);
        Assert.Empty(_flags.Writes);
    }
}
