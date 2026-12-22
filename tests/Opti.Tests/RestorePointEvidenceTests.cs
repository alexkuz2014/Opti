using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class RestorePointEvidenceTests
{
    [Fact]
    public void RequiresNewSequenceAndExactDescriptionOnTheSameRecord()
    {
        const string name = "Opti #abc";
        var before = new Dictionary<uint, string?> { [10] = "Old" };
        var after = new Dictionary<uint, string?>
        {
            [10] = name, [11] = "Windows Update", [12] = "Opti #ABC", [13] = name + "1", [14] = null,
        };
        Assert.False(RestorePointEvidence.Confirms(name, before, after));

        // Старая точка могла исчезнуть: рост числа записей не обязателен.
        var replaced = new Dictionary<uint, string?> { [11] = name };
        Assert.True(RestorePointEvidence.Confirms(name, before, replaced));
        before[10] = name;
        Assert.False(RestorePointEvidence.Confirms(name, before, replaced));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ApplyReportsAndJournalsOnlyVerifiedPoint_EvenWhenWmiReturnsSuccess(bool created)
    {
        string? requested = null;
        var points = new Dictionary<uint, string?> { [1] = "Opti session" };
        var restore = new WindowsRestorePointService(
            () => new Dictionary<uint, string?>(points),
            name =>
            {
                requested = name;
                if (created) points[2] = name;
                return 0;
            });
        var journal = new InMemoryChangeJournal();
        var apply = new ApplyService(InMemoryBackend.CreateRegistry(out _), journal, restore);
        var report = apply.Apply(TestProfiles.Load("desktop-rtx"), [new GameModeOnFix()], UserGoal.MaxFps, sessionId: "session");

        Assert.StartsWith("Opti session", requested);
        Assert.Equal(created ? requested : null, report.RestorePoint);
        Assert.Equal(report.RestorePoint, Assert.Single(journal.GetSessions()).RestorePoint);
        if (created) Assert.Null(report.RestorePointWarning);
        else Assert.Contains("не подтверждена", report.RestorePointWarning);
    }

    [Fact]
    public void DelayedVisibility_RetriesOnlyReadAndUsesUniqueNamesForRepeatedSessions()
    {
        int reads = 0;
        uint requests = 0;
        var points = new Dictionary<uint, string?>();
        var restore = new WindowsRestorePointService(
            () => ++reads == 2 ? new Dictionary<uint, string?>() : new Dictionary<uint, string?>(points),
            name => { points[++requests] = name; return 0; });

        var first = restore.TryCreate("Opti session", out var warning);
        Assert.Null(warning);
        Assert.Equal(points[1], first);
        Assert.Equal(1u, requests);
        var second = restore.TryCreate("Opti session", out warning);
        Assert.Null(warning);
        Assert.Equal(points[2], second);
        Assert.NotEqual(first, second);
    }

    [Theory]
    [InlineData(null, "код результата")]
    [InlineData(1058, "Защиту системы")]
    [InlineData(5, "код 5")]
    public void MissingOrFailedReturnCode_DoesNotReportSuccess(int? code, string reason)
    {
        int reads = 0;
        var restore = new WindowsRestorePointService(
            () => { reads++; return new Dictionary<uint, string?>(); }, _ => (uint?)code);

        Assert.Null(restore.TryCreate("Opti", out var warning));
        Assert.Contains(reason, warning);
        Assert.Equal(1, reads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReadFailure_IsNotAnEmptySnapshot(bool before)
    {
        bool requested = false;
        var restore = new WindowsRestorePointService(
            () => before || requested ? throw new TimeoutException("WMI timeout") : new Dictionary<uint, string?>(),
            _ => { requested = true; return 0; });

        Assert.Null(restore.TryCreate("Opti", out var warning));
        Assert.Contains("WMI timeout", warning);
        Assert.Equal(!before, requested);
    }
}
