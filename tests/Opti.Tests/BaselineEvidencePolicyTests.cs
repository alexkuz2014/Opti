using Opti.Measure.Stats;

namespace Opti.Tests;

public sealed class BaselineEvidencePolicyTests
{
    [Theory]
    [InlineData(0, 0, false, false)]
    [InlineData(400, 16, false, true)]
    [InlineData(299, 16, false, false)]
    [InlineData(300, 16, true, false)]
    [InlineData(300, 0, false, false)]
    [InlineData(300, double.NaN, false, false)]
    [InlineData(300, double.MaxValue, false, false)]
    public void SharedBaselinePolicyRejectsUnusableSeries(int frames, double step, bool warning, bool usable)
    {
        var run = new MeasurementRun
        {
            Label = "до",
            FrameTimesMs = Enumerable.Repeat(step, frames).ToList(),
            Warnings = warning ? ["Неполная запись"] : [],
        };
        Assert.Equal(usable, BaselineEvidence.IsUsable(run));
        Assert.Equal(usable, BaselineEvidence.CanUse([run]));
        Assert.False(BaselineEvidence.CanUse([]));
        Assert.False(BaselineEvidence.CanUse([run, new MeasurementRun { Label = "не записан" }]));
    }
}
