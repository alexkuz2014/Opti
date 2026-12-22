using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class StartupFlagRecheckTests
{
    private const string Root = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run|";
    private const string Notes = Root + "Notes", Radio = Root + "Radio";
    private static readonly StateValue Enabled = new(true, "Binary", "02000000");
    private static readonly StateValue ExternalOff = new(true, "Binary", "030000000123456789ABCDEF");
    private readonly InMemoryChangeJournal _journal = new();
    private readonly InMemoryBackend _flags = new(ChangeType.Registry);

    // Первый снимок — проверка всего списка, второй — чтение для журнала.
    private sealed class ChangingFlags(InMemoryBackend flags, Action beforeJournalRead) : IStateBackend
    {
        private int _reads;
        public ChangeType Type => ChangeType.Registry;
        public StateValue Read(string target)
        {
            if (target == Radio && ++_reads == 2) beforeJournalRead();
            return flags.Read(target);
        }
        public void Write(string target, StateValue value) => flags.Write(target, value);
    }

    private FixApplyResult Apply(Action beforeJournalRead, params string[] names)
    {
        var profile = new SystemProfile();
        foreach (var name in names)
            profile.Background.StartupItems.Add(new StartupItem { Name = name, ApprovedKey = Root + name, Enabled = true });
        var options = new Dictionary<string, IReadOnlyDictionary<string, string>>
        {
            [FixIds.StartupDisable] = new Dictionary<string, string> { ["items"] = string.Join('\n', names) },
        };
        var registry = new BackendRegistry([new ChangingFlags(_flags, beforeJournalRead)]);
        var report = new ApplyService(registry, _journal, null)
            .Apply(profile, [new StartupDisableFix()], UserGoal.MaxFps, options);
        return Assert.Single(report.Results);
    }

    [Theory]
    [InlineData("Binary", "030000000123456789ABCDEF")] // отключено вне Opti с собственным временем
    [InlineData("Binary", "06000000")]                 // по-прежнему включено, но флаг уже другой
    [InlineData("String", "02000000")]                 // те же символы, другой тип
    [InlineData("Binary", "FF000000")]                 // формат больше не поддерживается
    public void ReplacedApproval_IsNotOverwrittenOrClaimed(string kind, string value)
    {
        _flags.Seed(Radio, Enabled);
        var external = new StateValue(true, kind, value);
        var result = Apply(() => _flags.Seed(Radio, external), "Radio");

        Assert.Equal(FixOutcome.Failed, result.Outcome);
        Assert.Equal(external, _flags.Read(Radio));
        Assert.Empty(_flags.Writes);
        Assert.Empty(_journal.GetAll());
        Assert.Empty(result.Changes);
    }

    [Fact]
    public void NewlyCreatedApproval_WhenPreviouslyMissing_IsNotClaimed()
    {
        var result = Apply(() => _flags.Seed(Radio, Enabled), "Radio");

        Assert.Equal(FixOutcome.Failed, result.Outcome);
        Assert.Equal(Enabled, _flags.Read(Radio));
        Assert.Empty(_flags.Writes);
        Assert.Empty(_journal.GetAll());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LaterConflictOrLostReadAccess_CompensatesOnlyOurEarlierWrite(bool denied)
    {
        _flags.Seed(Notes, Enabled);
        _flags.Seed(Radio, Enabled);
        var result = Apply(() =>
        {
            if (denied) throw new UnauthorizedAccessException();
            _flags.Seed(Radio, ExternalOff);
        }, "Notes", "Radio");

        Assert.Equal(FixOutcome.Failed, result.Outcome);
        Assert.False(result.CompensationIncomplete);
        Assert.Empty(result.Changes);
        Assert.Equal(Notes, Assert.Single(result.Compensation!.Restored).Target);
        Assert.True(Assert.Single(_journal.GetAll()).RolledBack);
        Assert.Equal(new[] { Notes, Notes }, _flags.Writes.Select(w => w.Target));
        Assert.Equal(Enabled, _flags.Read(Notes));
        Assert.Equal(denied ? Enabled : ExternalOff, _flags.Read(Radio));
    }

    [Fact]
    public void StableApproval_StillChangesOnlyTheSelectedEntry()
    {
        _flags.Seed(Radio, Enabled);
        _flags.Seed(Notes, Enabled);
        var result = Apply(() => { }, "Radio");

        Assert.Equal(FixOutcome.Applied, result.Outcome);
        Assert.Equal(Radio, Assert.Single(_flags.Writes).Target);
        Assert.Equal(Enabled, Assert.Single(_journal.GetAll()).Previous);
        Assert.StartsWith("03000000", _flags.Read(Radio).Value);
        Assert.Equal(Enabled, _flags.Read(Notes));
    }
}
