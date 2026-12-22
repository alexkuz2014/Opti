using Opti.Measure.Capture;

namespace Opti.Tests;

public sealed class TimerObservationSummaryTests
{
    // Только готовые показания; Sleep и запрос системного разрешения не вызываются.
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1.99)]
    [InlineData(3, 2.98)]
    [InlineData(99, 98.02)]
    [InlineData(100, 99.01)]
    [InlineData(101, 100)]
    [InlineData(1000, 990.01)]
    public void P99_UsesTheSameLinearRankAsFrameTimes(int count, double expectedP99)
    {
        var samples = Enumerable.Range(1, count).Reverse().Select(i => (double)i).ToArray();
        var original = samples.ToArray();

        var result = TimerAccuracyTest.Summarize(samples, 0.5);

        Assert.Equal(count, result.Samples);
        Assert.Equal((count + 1) / 2.0, result.MeanMs, 10);
        Assert.Equal(expectedP99, result.P99Ms, 10);
        Assert.Equal(count, result.MaxMs);
        Assert.Equal(0.5, result.CurrentResolutionMs);
        Assert.Equal(original, samples);
    }

    [Fact]
    public void FractionalDurations_StayInMilliseconds_NotTimeBeyondOneMillisecond()
    {
        var result = TimerAccuracyTest.Summarize([0.75, 1.0, 2.0], null);
        Assert.Equal(1.25, result.MeanMs);
        Assert.Equal(1.98, result.P99Ms, 10);
        Assert.Equal(2, result.MaxMs);
        Assert.Null(result.CurrentResolutionMs);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(double.PositiveInfinity)]
    public void BadObservation_CannotBecomeAValidAverageOrAZero(double invalid) =>
        Assert.Throws<InvalidOperationException>(() => TimerAccuracyTest.Summarize([1.25, invalid, 2], 1));

    [Fact]
    public void OverflowingMean_IsNotReportedAsInfinity() =>
        Assert.Throws<InvalidOperationException>(() => TimerAccuracyTest.Summarize([double.MaxValue, double.MaxValue], 1));

    [Fact]
    public void EmptyInput_HasNoSummary() =>
        Assert.Throws<InvalidOperationException>(() => TimerAccuracyTest.Summarize([], null));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(double.PositiveInfinity)]
    public void MissingResolution_DoesNotEraseValidSleepMeasurements(double invalid)
    {
        var result = TimerAccuracyTest.Summarize([1.25, 1.25], invalid);
        Assert.Null(result.CurrentResolutionMs);
        Assert.Equal(2, result.Samples);
        Assert.Equal(1.25, result.MeanMs);
        Assert.Equal(1.25, result.P99Ms);
    }
}
