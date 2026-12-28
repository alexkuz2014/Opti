using Opti.Workflow.Stutter;

namespace Opti.Tests;

public sealed class AntiStutterOfflineLabTests
{
    [Theory]
    [InlineData(AntiStutterLabMode.Game)]
    [InlineData(AntiStutterLabMode.Application)]
    [InlineData(AntiStutterLabMode.MonitorAll)]
    public async Task DemoShowsOnlySyntheticObservationsAndCannotBeComparable(AntiStutterLabMode mode)
    {
        var steps = new List<AntiStutterLabStep>();
        var result = await new AntiStutterOfflineLab().RunDemoAsync(mode, new InlineProgress(steps.Add));
        Assert.Equal(Enum.GetValues<AntiStutterLabStep>(), steps);
        Assert.Equal(mode, result.Mode);
        Assert.InRange(result.ReportedObservations, 1, 500);
        if (mode == AntiStutterLabMode.MonitorAll) Assert.Null(result.ObservedIntervals);
        else Assert.InRange(result.ObservedIntervals ?? -1, 1, result.ReportedObservations - 1);
        if (mode == AntiStutterLabMode.Game) Assert.Equal(3, result.SyntheticGpuAlignedWindows);
        else Assert.Null(result.SyntheticGpuAlignedWindows);
        if (mode == AntiStutterLabMode.MonitorAll) Assert.Null(result.SyntheticLongEpisodeCount);
        else Assert.Equal(3, result.SyntheticLongEpisodeCount);
        Assert.False(result.HasNativeEvidence);
        Assert.False(result.IsComparable);
        Assert.False(AntiStutterOfflineLab.NativeCaptureAvailable);
        Assert.Contains("Синтетические данные", result.Summary);
        Assert.Contains("не измерение вашего ПК", result.Summary);
        Assert.NotEmpty(result.Recommendation);
    }

    [Fact]
    public async Task CancellationPreventsPublicationOfADemoResult()
    {
        using var cts = new CancellationTokenSource();
        var steps = new List<AntiStutterLabStep>();
        var progress = new InlineProgress(step =>
        {
            steps.Add(step);
            if (step == AntiStutterLabStep.Capture) cts.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new AntiStutterOfflineLab().RunDemoAsync(AntiStutterLabMode.Game, progress, cts.Token));
        Assert.DoesNotContain(AntiStutterLabStep.Review, steps);
    }

    [Fact]
    public async Task UnrecognizedModeIsNotSilentlyTurnedIntoWholePcCapture()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => new AntiStutterOfflineLab().RunDemoAsync((AntiStutterLabMode)0, null));
    }

    private sealed class InlineProgress(Action<AntiStutterLabStep> onReport) : IProgress<AntiStutterLabStep>
    {
        public void Report(AntiStutterLabStep value) => onReport(value);
    }
}
