using Opti.Core.Fixes;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class RollbackReportReviewTests
{
    private static ChangeRecord Entry() => new()
    {
        FixId = FixIds.GameModeOn, SessionId = "fixture", Type = ChangeType.Registry,
        Target = "descriptive-fake-target", Before = StateValue.DWord(0), After = StateValue.DWord(1),
    };

    [Fact]
    public void EmptyAndDeliberatelyRetainedLaterLayersAreNotRollbackErrors()
    {
        var report = new RollbackReport();
        Assert.False(report.RequiresReview);
        report.Restored.Add(Entry());
        report.SkippedSupersededBy.Add(Entry());
        Assert.False(report.RequiresReview);
    }

    [Fact]
    public void UnknownCurrentValueOrAnyWriteErrorRequiresReviewEvenWithOtherRestores()
    {
        var report = new RollbackReport();
        report.Restored.Add(Entry());
        report.SkippedChangedExternally.Add(Entry());
        Assert.True(report.RequiresReview);
        report.SkippedChangedExternally.Clear();
        report.Errors.Add("normal-fake-readback-failure");
        Assert.True(report.RequiresReview);
    }
}
