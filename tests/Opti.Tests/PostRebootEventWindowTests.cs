using Opti.Core.Fixes;
using Opti.Core.Json;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class PostRebootEventWindowTests
{
    private static readonly DateTimeOffset Applied =
        new DateTimeOffset(2024, 3, 4, 12, 30, 0, TimeSpan.FromHours(2)).AddTicks(5200);

    [Fact]
    public void OlderRowsInSameMillisecondAreNotEvidenceForRollback()
    {
        var old = Applied.AddTicks(-1).ToOffset(TimeSpan.FromHours(7));
        var report = Run(Applied, new Events([Event(old), Event(Applied.AddDays(-1))]));
        Assert.True(report.Healthy);
        Assert.False(report.SuggestRollback);
        Assert.Empty(report.ReadErrors);
        Assert.Empty(report.Crashes);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("simultaneous")]
    [InlineData("future")]
    public void UncertainTimeNeverBecomesEitherANewCrashOrAHealthyCheck(string condition)
    {
        var stamp = condition switch
        {
            "unknown" => default,
            "simultaneous" => Applied.ToUniversalTime(),
            "future" => DateTimeOffset.MaxValue,
            _ => throw new ArgumentException(condition),
        };
        var report = Run(Applied, new Events([Event(stamp)]));
        Assert.False(report.Healthy);
        Assert.False(report.SuggestRollback);
        Assert.Empty(report.Crashes);
        Assert.Contains("Неоднозначных записей: 1", Assert.Single(report.ReadErrors));
    }

    [Fact]
    public void PartialLogPreservesIndependentNewCrashAndRecordsUncertainty()
    {
        var valid = Event(Applied.AddTicks(1).ToOffset(TimeSpan.FromHours(-7)));
        var report = Run(Applied, new Events([Event(default), Event(Applied.AddTicks(-2)), valid, Event(DateTimeOffset.MaxValue)]));
        var saved = OptiJson.Deserialize<PostRebootReport>(OptiJson.Serialize(report));
        Assert.True(saved.SuggestRollback);
        Assert.False(saved.Healthy);
        Assert.Equal(valid, Assert.Single(saved.Crashes));
        Assert.Contains("Неоднозначных записей: 2", Assert.Single(saved.ReadErrors));
        Assert.Equal(1, saved.Verified);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BadApplicationTimeDoesNotQueryUnboundedHistoryOrClaimSuccess(bool future)
    {
        var source = new Events([Event(Applied)]);
        var report = Run(future ? DateTimeOffset.MaxValue : default, source, expectQuery: false);
        Assert.False(report.Healthy);
        Assert.False(report.SuggestRollback);
        Assert.Empty(report.Crashes);
        Assert.Contains("время применения", Assert.Single(report.ReadErrors));
    }

    private static CrashEvent Event(DateTimeOffset time) => new(time, 41, "fixture", "fixture");

    private static PostRebootReport Run(DateTimeOffset applied, Events source, bool expectQuery = true)
    {
        var backend = new InMemoryBackend(ChangeType.Registry);
        var journal = new InMemoryChangeJournal();
        var record = new ChangeRecord
        {
            SessionId = "fixture", FixId = "example", Type = backend.Type, Target = "key",
            Before = StateValue.Missing, After = StateValue.DWord(1),
        };
        backend.Seed(record.Target, record.After);
        journal.Append(record);

        var report = new PostRebootCheck(new BackendRegistry([backend]), journal, source).Run(record.SessionId, applied);

        if (expectQuery) Assert.Equal(applied, Assert.Single(source.Queries));
        else Assert.Empty(source.Queries);
        Assert.Equal(1, report.Verified);
        Assert.Empty(report.NotApplied);
        Assert.Empty(backend.Writes);
        Assert.Same(record, Assert.Single(journal.GetAll()));
        Assert.False(record.RolledBack);
        return report;
    }

    // Намеренно возвращает и пограничные события: системный фильтр менее точен, чем метки записей.
    private sealed class Events(IReadOnlyList<CrashEvent> rows) : ICrashEventSource
    {
        public List<DateTimeOffset> Queries { get; } = new();
        public IReadOnlyList<CrashEvent> Since(DateTimeOffset time)
        {
            Queries.Add(time);
            return rows;
        }
    }
}
