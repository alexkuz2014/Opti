using Opti.Core.Fixes;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class HomeJournalFixCountTests
{
    private sealed class Screen : IStateBackend
    {
        public ChangeType Type => ChangeType.Display;
        public int Reads { get; private set; }
        public int Writes { get; private set; }

        public StateValue Read(string target)
        {
            Reads++;
            return target switch
            {
                "blocked" => throw new UnauthorizedAccessException(),
                "different" => StateValue.Str("60"),
                _ => StateValue.Str("144"),
            };
        }

        public void Write(string target, StateValue value) => Writes++;
    }

    private readonly Screen _screen = new();
    private readonly ViewModelTests.FakeServices _svc;
    private readonly MainViewModel _main;

    public HomeJournalFixCountTests()
    {
        _svc = new ViewModelTests.FakeServices(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")),
            "laptop-optimus", _ => 8, new BackendRegistry([_screen]));
        _main = new MainViewModel(_svc);
    }

    private long Add(string fix, string target, ChangeType type = ChangeType.Display, long? parent = null) =>
        _svc.Journal.Append(new ChangeRecord
        {
            SessionId = "sample", Type = type, Target = target, FixId = fix, ParentId = parent,
            Before = StateValue.Str("60"), After = StateValue.Str(fix == "older" ? "120" : "144"),
        });

    [Theory]
    [InlineData("blocked", "Не удалось проверить настроек: 1", false)]
    [InlineData("different", "Подтверждённых отклонений: 1", true)]
    [InlineData("matching", null, false)]
    public void NoSession_JournalCountAndExistingDriftCheckRemainSeparate(string target, string? notice, bool drift)
    {
        Add(FixIds.DisplayMaxHz, target);
        _main.Home.Refresh();

        Assert.Null(_main.Session);
        Assert.Equal("В журнале Opti: 1 исправление", _main.Home.ActiveChangesText);
        if (notice is null) Assert.Null(_main.Home.DriftText);
        else Assert.Contains(notice, _main.Home.DriftText);
        Assert.Equal(drift, _main.Home.HasDriftChanges);
        Assert.Equal(1, _screen.Reads);
        Assert.Equal(0, _screen.Writes);
    }

    [Fact]
    public void GroupsValuesByFixIdEvenWhenAnOlderLayerIsCoveredAndFilesAreNotChecked()
    {
        var older = Add("older", "primary");
        Add("newer", "primary", parent: older);
        Add("newer", "secondary");
        Add("file", "metadata-only", ChangeType.File);

        _main.Home.Refresh();

        Assert.Equal("В журнале Opti: 3 исправления", _main.Home.ActiveChangesText);
        Assert.Null(_main.Home.DriftText);
        Assert.Equal(2, _screen.Reads);
        Assert.Equal(0, _screen.Writes);
    }

    [Fact]
    public void RetiredOnlyIsHiddenAndAnOpenSessionUsesTheSameUnit()
    {
        var row = Add("retired", "inactive");
        _svc.Journal.MarkRolledBack(row, DateTimeOffset.UtcNow);
        _main.Home.Refresh();
        Assert.Null(_main.Home.ActiveChangesText);
        for (int i = 0; i < 5; i++) Add($"fix-{i}", $"display-{i}");

        _main.Session = new TuneSession { Id = "sample" };

        Assert.Equal("В журнале Opti: 5 исправлений", _main.Home.ActiveChangesText);
        Assert.Equal(5, _screen.Reads);
        Assert.Equal(0, _screen.Writes);
    }
}
