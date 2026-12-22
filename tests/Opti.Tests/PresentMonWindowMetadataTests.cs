using Opti.Core.Json;
using Opti.Measure.Capture;
using Opti.Measure.Stats;
using Opti.Workflow.Measuring;

namespace Opti.Tests;

public sealed class PresentMonWindowMetadataTests
{
    private const string Flip = "Hardware: Independent Flip";
    private const string Composed = "Composed: Flip";
    private const string Header = "Application,ProcessID,MsBetweenPresents,PresentMode,MsPCLatency,DisplayLatency\n";

    private static string Rows(int count, string values) =>
        string.Concat(Enumerable.Repeat($"fixture.exe,42,{values}\n", count));

    private static MeasurementRun Measure(IReadOnlyList<PresentMonProcessData> raw, int warmup = 1) =>
        GameCaptureEvidence.FromPresentMon(new MeasureRequest("тест", 4, warmup, "fixture", "эпизод"), raw,
            (name, scene) => new RunConditions { ProcessName = name, Scenario = scene, OnAcPower = true });

    private static MeasurementRun FromRows(string rows, int warmup = 1) =>
        Measure(PresentMonCsv.Parse(new StringReader(Header + rows)), warmup);

    [Fact]
    public void ActiveModesAndLatencies_AreCalculatedOverExactlyTheRetainedRows()
    {
        var csv = Header + Rows(100, $"10,{Composed},100,90") +
            Rows(300, $"10,{Flip},12,8") + Rows(100, $"10,{Composed},20,4");
        var raw = PresentMonCsv.Parse(new StringReader(csv));
        var whole = Assert.Single(raw);
        var run = Measure(raw);

        Assert.True(run.IsReliable);
        Assert.Equal(400, run.FrameTimesMs.Count);
        Assert.Equal(300, run.PresentModes[Flip]);
        Assert.Equal(100, run.PresentModes[Composed]);
        Assert.Equal(0.75, run.IndependentFlipShare);
        Assert.Equal(14, run.AvgPcLatencyMs);
        Assert.Equal(7, run.AvgFrameStartToDisplayMs);

        // Публичные исходные списки по-прежнему описывают весь CSV и не меняются вместе с результатом.
        run.PresentModes.Clear();
        Assert.Equal(500, whole.FrameTimesMs.Count);
        Assert.Equal(200, whole.PresentModes[Composed]);
        Assert.Equal(0.6, whole.IndependentFlipShare);
        Assert.Equal(500, whole.PcLatencyMs.Count);
        Assert.Equal(90, whole.FrameStartToDisplayMs[0]);
        Assert.Equal(0.75, Measure(raw).IndependentFlipShare);
    }

    [Fact]
    public void LegacyColumns_ExcludeAFrameStraddlingWarmupAndDoNotRequirePcLatency()
    {
        const string oldHeader = "Application,ProcessID,msBetweenPresents,PresentMode,msUntilDisplayed\n";
        var csv = oldHeader + Rows(95, "10,NA,NA") + Rows(1, $"100,{Flip},500") + Rows(400, $"10,{Composed},8");
        var run = Measure(PresentMonCsv.Parse(new StringReader(csv)));
        Assert.Equal(400, run.FrameTimesMs.Count);
        Assert.Equal(400, Assert.Single(run.PresentModes).Value);
        Assert.Equal(0, run.IndependentFlipShare);
        Assert.Null(run.AvgPcLatencyMs);
        Assert.Equal(8, run.AvgPresentCallToDisplayMs);
        Assert.Null(run.AvgFrameStartToDisplayMs);
    }

    [Theory]
    [InlineData("")]
    [InlineData("NA")]
    [InlineData("bad")]
    [InlineData("0")]
    [InlineData("-2")]
    [InlineData("1e500")]
    public void OneMissingActivePcLatency_CannotBorrowAWarmupValueOrSuppressOtherFields(string pc)
    {
        var run = FromRows(Rows(100, $"10,{Flip},6,9") + Rows(1, $"10,{Flip},{pc},9") + Rows(399, $"10,{Flip},7,9"));
        Assert.True(run.IsReliable);
        Assert.Null(run.AvgPcLatencyMs);
        Assert.Equal(9, run.AvgFrameStartToDisplayMs);
        Assert.Equal(1, run.IndependentFlipShare);
        Assert.DoesNotContain("Infinity", OptiJson.Serialize(run));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("NA")]
    [InlineData("n/a")]
    [InlineData("Unknown")]
    public void MissingActiveMode_DoesNotImplyZeroOrHundredPercent(string mode)
    {
        var run = FromRows(Rows(399, $"10,{Flip},10,11") + Rows(1, $"10,{mode},10,11"), warmup: 0);
        Assert.True(run.IsReliable);
        Assert.Empty(run.PresentModes);
        Assert.Null(run.IndependentFlipShare);
        Assert.Equal(10, run.AvgPcLatencyMs);
        Assert.Equal(11, run.AvgFrameStartToDisplayMs);
    }

    [Fact]
    public void TruncatedActiveRow_LosesOnlyTheMissingField()
    {
        var run = FromRows(Rows(100, "10,NA,NA,20") + Rows(399, $"10,{Flip},12,9") + Rows(1, $"10,{Flip},12"));
        Assert.Null(run.AvgFrameStartToDisplayMs);
        Assert.Equal(12, run.AvgPcLatencyMs);
        Assert.Equal(1, run.IndependentFlipShare);
        Assert.Equal(400, run.PresentModes[Flip]);
    }

    [Fact]
    public void RowsWithoutUsableFrameTime_CannotSupplyOrShiftOptionalValues()
    {
        var run = FromRows(Rows(100, "10,NA,NA,NA") + Rows(100, $"10,{Flip},12,8") +
            Rows(1, $"NA,{Composed},400,400") + Rows(1, $"0,{Composed},400,400") +
            Rows(300, $"10,{Flip},12,8") + Rows(1, $"1e500,{Composed},400,400"));
        Assert.False(run.IsReliable); // Переполнение интервала по-прежнему не скрыто.
        Assert.Equal(400, run.FrameTimesMs.Count);
        Assert.Equal(400, Assert.Single(run.PresentModes).Value);
        Assert.Equal(1, run.IndependentFlipShare);
        Assert.Equal(12, run.AvgPcLatencyMs);
        Assert.Equal(8, run.AvgFrameStartToDisplayMs);
    }

    [Fact]
    public void MissingOptionalColumns_AreNotInvented()
    {
        var raw = PresentMonCsv.Parse(new StringReader("Application,ProcessID,MsBetweenPresents\n" + Rows(500, "10")));
        var run = Measure(raw);
        Assert.True(run.IsReliable);
        Assert.Empty(run.PresentModes);
        Assert.Null(run.IndependentFlipShare);
        Assert.Null(run.AvgPcLatencyMs);
        Assert.Null(run.AvgFrameStartToDisplayMs);
    }
}
