using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class QuickAccessPreferenceDriftTests : IStateBackend
{
    private static readonly Tweak Pair = TweakCatalog.Find("NO_RECENT_IN_QUICK_ACCESS")!;
    private static readonly string[] Keys = Pair.Values.Select(v => Targets.Reg(v.Key, v.Name)).ToArray();
    private static readonly StateValue Hidden = StateValue.DWord(0), Shown = StateValue.DWord(1);
    private static string Alias(string key) => key.Replace("HKCU", "HKEY_CURRENT_USER").ToLowerInvariant();

    private readonly InMemoryBackend _registry = new(ChangeType.Registry);
    private readonly InMemoryChangeJournal _journal = new();
    private readonly List<string> _reads = [];
    private readonly DriftService _drift;
    private string? _denied;

    public QuickAccessPreferenceDriftTests() => _drift = new DriftService(new BackendRegistry([this]), _journal);

    ChangeType IStateBackend.Type => ChangeType.Registry;
    StateValue IStateBackend.Read(string target)
    {
        _reads.Add(target);
        return _denied == target ? throw new UnauthorizedAccessException() : _registry.Read(target);
    }
    void IStateBackend.Write(string target, StateValue value) => _registry.Write(target, value);

    private ChangeRecord Record(string target, string? fix = null, StateValue? before = null,
        StateValue? after = null, StateValue? previous = null, long? parent = null)
    {
        var row = new ChangeRecord
        {
            SessionId = TweakService.SessionId, Type = ChangeType.Registry, Target = target, FixId = fix ?? Pair.FixId,
            Before = before ?? Shown, Previous = previous, ParentId = parent, After = after ?? Hidden,
        };
        _journal.Append(row);
        return row;
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(1, 0, 0)]
    [InlineData(0, 1, 1)]
    [InlineData(1, 1, 1)]
    [InlineData(0, null, 1)]
    [InlineData(1, null, 1)]
    public void SingleOwnedSettingNeverClaimsOrReadsItsSibling(int index, int? value, int review)
    {
        var key = Keys[index];
        var row = Record(key, before: StateValue.Missing, previous: StateValue.Missing);
        var live = value is int n ? StateValue.DWord((uint)n) : StateValue.Missing;
        _registry.Seed(key, live);
        _denied = Keys[1 - index];
        var supplied = new DriftItem(row, live);
        Assert.Equal(0, _drift.Restore([supplied]));
        Assert.Empty(_reads);

        Assert.Empty(_drift.Check());
        Assert.Equal(review, _drift.QuickAccessReviewCount);
        Assert.Equal(0, _drift.UnreadableCount);
        Assert.Equal(0, _drift.Restore([supplied]));
        Assert.Equal(key, Assert.Single(_reads));
        Assert.Empty(_registry.Writes);
        Assert.Same(row, Assert.Single(_journal.GetAll()));
        Assert.False(row.RolledBack);
    }

    [Fact]
    public void AliasDeduplicationIsPerValue_AndOnlyActiveOwnersCount()
    {
        var older = Record(Keys[0]);
        var latest = Record(Alias(Keys[0]));
        var sibling = Record(Alias(Keys[1]));
        _registry.Seed(latest.Target, Shown);
        _registry.Seed(older.Target, Hidden);
        Assert.Empty(_drift.Check());
        Assert.Equal(new[] { latest.Target, sibling.Target }, _reads);
        Assert.Equal(2, _drift.QuickAccessReviewCount);
        Assert.Equal(0, _drift.UnreadableCount);
        Assert.Equal(0, _drift.Restore([new DriftItem(latest, Shown), new DriftItem(sibling, StateValue.Missing)]));

        _journal.MarkRolledBack(latest.Id, DateTimeOffset.UtcNow);
        Assert.Empty(_drift.Check());
        Assert.Equal(1, _drift.QuickAccessReviewCount);
        _journal.MarkRolledBack(sibling.Id, DateTimeOffset.UtcNow);
        _reads.Clear();
        Assert.Empty(_drift.Check());
        Assert.Equal(0, _drift.QuickAccessReviewCount);
        Assert.Equal(older.Target, Assert.Single(_reads));
        Assert.Empty(_registry.Writes);
    }

    [Theory]
    [InlineData("denied")]
    [InlineData("wrong-kind")]
    [InlineData("non-binary")]
    [InlineData("incomplete")]
    [InlineData("wrong-owner")]
    [InlineData("wrong-prior")]
    [InlineData("already-hidden")]
    [InlineData("wrong-after")]
    [InlineData("unproven-parent")]
    [InlineData("conflict")]
    public void UnknownOneSideCannotEraseIndependentEvidenceOrAuthorizeRestore(string fault)
    {
        var key = Keys[0];
        var first = Record(key, fix: fault == "wrong-owner" ? "other" : Pair.FixId,
            before: fault == "wrong-prior" ? StateValue.Str("1") : fault == "already-hidden" ? Hidden : Shown,
            after: fault == "wrong-after" ? StateValue.Str("0") : Hidden,
            previous: fault == "conflict" ? StateValue.Missing : null,
            parent: fault == "unproven-parent" ? 17 : null);
        var second = Record(Keys[1]);
        var live = fault switch
        {
            "wrong-kind" => StateValue.Str("0"),
            "non-binary" => StateValue.DWord(2),
            "incomplete" => new StateValue(false, "DWord"),
            _ => Shown,
        };
        if (fault == "denied") _denied = key;
        _registry.Seed(key, live);
        _registry.Seed(second.Target, Shown);
        Assert.Empty(_drift.Check());
        Assert.Equal(1, _drift.QuickAccessReviewCount);
        Assert.Equal(1, _drift.UnreadableCount);
        Assert.Equal(0, _drift.Restore([new DriftItem(first, live), new DriftItem(second, Shown)]));
        Assert.Empty(_registry.Writes);
        Assert.Equal(new[] { first, second }, _journal.GetAll());
        Assert.All(_journal.GetAll(), row => Assert.False(row.RolledBack));
    }

    [Fact]
    public void NearbyValuesAndOtherHivesStayOutsideTheGuard()
    {
        string[] others = [Keys[0] + "Backup", Keys[1].Replace("HKCU", "HKLM"), "other|ShowFrequent"];
        foreach (var target in others) Record(target, "other");
        Assert.Equal(others, _drift.Check().Select(item => item.Record.Target));
        Assert.Equal(0, _drift.QuickAccessReviewCount);
        Assert.Equal(0, _drift.UnreadableCount);
        Assert.Empty(_registry.Writes);
    }
}
