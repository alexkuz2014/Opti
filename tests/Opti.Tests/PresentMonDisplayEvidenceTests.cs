using System.Text.Json;
using Opti.Core.Json;
using Opti.Measure.Capture;
using Opti.Measure.Stats;
using Opti.Workflow.Measuring;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class PresentMonDisplayEvidenceTests
{
    private static string Rows(int count, string values) =>
        string.Concat(Enumerable.Repeat($"fixture.exe,42,10,{values}\n", count));

    private static MeasurementRun Run(string fields, string rows, int warmup = 0)
    {
        var csv = "Application,ProcessID,MsBetweenPresents," + fields + "\n" + rows;
        return GameCaptureEvidence.FromPresentMon(new MeasureRequest("display fixture", 4, warmup, "fixture", "repeat"),
            PresentMonCsv.Parse(new StringReader(csv)),
            (name, scene) => new RunConditions { ProcessName = name, Scenario = scene, OnAcPower = true });
    }

    private static JsonElement Json(MeasurementRun run) => JsonSerializer.SerializeToElement(run, OptiJson.Options);

    [Theory]
    [InlineData("DisplayLatency,MsUntilDisplayed", "101,103", "33,7")]
    [InlineData("msuntildisplayed,displaylatency", "103,101", "7,33")]
    public void SameCaptureKeepsBothStartingPointsAndDiscardsWarmup(string columns, string warm, string active)
    {
        var run = Run(columns, Rows(100, warm) + Rows(400, active), warmup: 1);

        Assert.True(run.IsReliable);
        Assert.Equal(400, run.FrameTimesMs.Count);
        var json = Json(run);
        Assert.Equal(33d, json.GetProperty("avgFrameStartToDisplayMs").GetDouble());
        Assert.Equal(7d, json.GetProperty("avgPresentCallToDisplayMs").GetDouble());
        var headerEvidence = json.GetProperty("presentMonDisplayColumns");
        Assert.True(headerEvidence.GetProperty("displayLatency").GetBoolean());
        Assert.True(headerEvidence.GetProperty("msUntilDisplayed").GetBoolean());
        Assert.False(json.TryGetProperty("avgDisplayLatencyMs", out _));

        var reopened = OptiJson.Deserialize<MeasurementRun>(json.GetRawText());
        Assert.Equal(33d, Json(reopened).GetProperty("avgFrameStartToDisplayMs").GetDouble());
        Assert.Equal(7d, Json(reopened).GetProperty("avgPresentCallToDisplayMs").GetDouble());
        Assert.Equal(run.PresentMonDisplayColumns, reopened.PresentMonDisplayColumns);
    }

    [Theory]
    [InlineData("")]
    [InlineData("NA")]
    [InlineData("0")]
    [InlineData("-2")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    public void OneMissingFrameStartSampleOnlyWithholdsThatMetric(string missing)
    {
        var run = Run("DisplayLatency,MsUntilDisplayed",
            Rows(100, "99,80") + Rows(399, "24,6") + Rows(1, $"{missing},6"), warmup: 1);

        Assert.True(run.IsReliable);
        var json = Json(run);
        Assert.False(json.TryGetProperty("avgFrameStartToDisplayMs", out _));
        Assert.Equal(6d, json.GetProperty("avgPresentCallToDisplayMs").GetDouble());
        Assert.Equal(new PresentMonDisplayTimingColumns(true, true), run.PresentMonDisplayColumns);
    }

    [Fact]
    public void OneMissingPresentCallSampleOnlyWithholdsThatMetric()
    {
        var run = Run("DisplayLatency,MsUntilDisplayed", Rows(399, "24,6") + Rows(1, "24,NA"));

        Assert.True(run.IsReliable);
        var json = Json(run);
        Assert.Equal(24d, json.GetProperty("avgFrameStartToDisplayMs").GetDouble());
        Assert.False(json.TryGetProperty("avgPresentCallToDisplayMs", out _));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("")]
    [InlineData("NA")]
    [InlineData("2")]
    [InlineData("0.0")]
    [InlineData(null)]
    public void DropOrUnverifiedRowWithholdsDisplayTimingButKeepsOtherEvidence(string? dropped)
    {
        const string fields = "DisplayLatency,MsUntilDisplayed,PresentMode,MsPCLatency,Dropped";
        const string unconfirmed = "97,89,Composed: Flip,3";
        var run = Run(fields, Rows(399, "24,6,Composed: Flip,3,0")
            + Rows(1, dropped is null ? unconfirmed : $"{unconfirmed},{dropped}"));

        Assert.True(run.IsReliable);
        Assert.Equal(400, run.FrameTimesMs.Count);
        Assert.All(run.FrameTimesMs, value => Assert.Equal(10d, value));
        Assert.Equal(400, run.PresentModes["Composed: Flip"]);
        Assert.Equal(3d, run.AvgPcLatencyMs);
        Assert.Equal(new PresentMonDisplayTimingColumns(true, true), run.PresentMonDisplayColumns);
        Assert.Null(run.AvgFrameStartToDisplayMs);
        Assert.Null(run.AvgPresentCallToDisplayMs);
    }

    [Theory]
    [InlineData("0,0")]
    [InlineData("0,1")]
    [InlineData("1,0")]
    public void DuplicateDropColumnCannotConfirmDisplayEvenWhenItAgrees(string dropped)
    {
        var run = Run("DisplayLatency,MsUntilDisplayed,Dropped,dropped", Rows(400, $"24,6,{dropped}"));

        Assert.True(run.IsReliable);
        Assert.Equal(400, run.FrameTimesMs.Count);
        Assert.Null(run.AvgFrameStartToDisplayMs);
        Assert.Null(run.AvgPresentCallToDisplayMs);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData(", dRoPpEd", ", 0 ")]
    public void AbsentOrConfirmedDropColumnPreservesDisplayEvidence(string field, string value)
    {
        var run = Run($"DisplayLatency,MsUntilDisplayed{field}", Rows(400, $"24,6{value}"));

        Assert.True(run.IsReliable);
        Assert.Equal(24d, run.AvgFrameStartToDisplayMs);
        Assert.Equal(6d, run.AvgPresentCallToDisplayMs);
    }

    [Fact]
    public void DropDuringWarmupDoesNotHideVerifiedActiveWindow()
    {
        var run = Run("DisplayLatency,MsUntilDisplayed,Dropped",
            Rows(100, "97,89,1") + Rows(400, "24,6,0"), warmup: 1);

        Assert.True(run.IsReliable);
        Assert.Equal(400, run.FrameTimesMs.Count);
        Assert.Equal(24d, run.AvgFrameStartToDisplayMs);
        Assert.Equal(6d, run.AvgPresentCallToDisplayMs);
    }

    [Fact]
    public void DroppedRowDoesNotAppearInRawDisplaySamples()
    {
        using var csv = new StringReader("Application,ProcessID,MsBetweenPresents,DisplayLatency,MsUntilDisplayed,Dropped\n"
            + Rows(1, "24,6,0") + Rows(1, "97,89,1"));
        var data = Assert.Single(PresentMonCsv.Parse(csv));

        Assert.Equal(2, data.FrameTimesMs.Count);
        Assert.Equal(24d, Assert.Single(data.FrameStartToDisplayMs));
        Assert.Equal(6d, Assert.Single(data.PresentCallToDisplayMs));
    }

    [Fact]
    public void DuplicatedConfirmedHeaderDoesNotShadowThePresentCallSeries()
    {
        var run = Run("DisplayLatency,displaylatency,MsUntilDisplayed", Rows(400, "24,44,6"));

        Assert.True(run.IsReliable);
        var json = Json(run);
        Assert.False(json.TryGetProperty("avgFrameStartToDisplayMs", out _));
        Assert.Equal(6d, json.GetProperty("avgPresentCallToDisplayMs").GetDouble());
        Assert.Equal(new PresentMonDisplayTimingColumns(false, true), run.PresentMonDisplayColumns);
    }

    [Fact]
    public void PreviouslyRecognizedButUnverifiedHeaderCannotBecomeTypedEvidence()
    {
        var run = Run("MsDisplayLatency", Rows(400, "24"));
        Assert.True(run.IsReliable);
        Assert.Null(run.AvgFrameStartToDisplayMs);
        Assert.Null(run.AvgPresentCallToDisplayMs);
        Assert.Null(run.PresentMonDisplayColumns);
        Assert.False(Json(run).TryGetProperty("avgDisplayLatencyMs", out _));
    }

    [Fact]
    public void Default231RelevantColumnsKeepOnlyPresentCallTiming()
    {
        const string header = "Application,ProcessID,SwapChainAddress,TimeInSeconds,MsBetweenPresents,MsBetweenDisplayChange,MsInPresentAPI,MsRenderPresentLatency,MsUntilDisplayed,MsPCLatency,CPUStartTimeInSeconds,MsBetweenAppStart";
        const string row = "fixture.exe,42,0x1,1,10,9,0.2,2,7,NA,0.997,12";
        var csv = header + "\n" + string.Concat(Enumerable.Repeat(row + "\n", 400));
        var run = GameCaptureEvidence.FromPresentMon(new MeasureRequest("display fixture", 4, 0, "fixture", "repeat"),
            PresentMonCsv.Parse(new StringReader(csv)),
            (name, scene) => new RunConditions { ProcessName = name, Scenario = scene, OnAcPower = true });

        Assert.True(run.IsReliable);
        Assert.Equal(7d, run.AvgPresentCallToDisplayMs);
        Assert.Null(run.AvgFrameStartToDisplayMs);
        Assert.Equal(new PresentMonDisplayTimingColumns(false, true), run.PresentMonDisplayColumns);
        Assert.All(run.FrameTimesMs, value => Assert.Equal(10d, value));
    }

    [Fact]
    public void ExplicitV2MetricsWithoutPresentIntervalsIsNotAComparableRun()
    {
        using var csv = new StringReader("Application,ProcessID,SwapChainAddress,CPUStartTime,FrameTime,CPUBusy,CPUWait,DisplayLatency,DisplayedTime\nfixture.exe,42,0x1,1,10,3,7,12,10\n");
        var issue = Assert.Throws<InvalidDataException>(() => PresentMonCsv.Parse(csv));
        Assert.Contains("FrameTime", issue.Message);
        Assert.Contains("MsBetweenPresents", issue.Message);
    }

    [Fact]
    public void RenderCompleteDoesNotStandInForEitherDisplayEvent()
    {
        var run = Run("MsUntilRenderComplete", Rows(400, "8"));

        Assert.True(run.IsReliable);
        var json = Json(run);
        Assert.False(json.TryGetProperty("avgFrameStartToDisplayMs", out _));
        Assert.False(json.TryGetProperty("avgPresentCallToDisplayMs", out _));
        Assert.False(json.TryGetProperty("avgDisplayLatencyMs", out _));
    }

    [Fact]
    public void CpuFrameTimeDoesNotStandInForIntervalsBetweenPresentCalls()
    {
        using var csv = new StringReader("Application,ProcessID,CPUFrameTime,DisplayLatency\nfixture.exe,42,10,8\n");
        Assert.Throws<InvalidDataException>(() => PresentMonCsv.Parse(csv));
    }

    [Fact]
    public void UntypedOldJsonRoundTripsButIsNeverTreatedAsACurrentOrLegacyMeasurement()
    {
        const string oldJson = """
            {"label":"historical fixture","source":"PresentMon","frameTimesMs":[10],"avgDisplayLatencyMs":27182.5}
            """;
        var run = OptiJson.Deserialize<MeasurementRun>(oldJson);
        var json = Json(run);
        Assert.Equal(27182.5d, json.GetProperty("avgDisplayLatencyMs").GetDouble());
        Assert.False(json.TryGetProperty("avgFrameStartToDisplayMs", out _));
        Assert.False(json.TryGetProperty("avgPresentCallToDisplayMs", out _));
        Assert.False(json.TryGetProperty("presentMonDisplayColumns", out _));

        var html = HtmlReport.Build(new ReportData { Session = new TuneSession { Before = [run] } });
        Assert.Contains("точка отсчёта неизвестна", html);
        Assert.DoesNotContain("27182,5 мс", html);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("ETW")]
    [InlineData("unknown")]
    public void OtherSourceCannotContributePresentMonDisplayEvidence(string? source)
    {
        var before = Run("DisplayLatency,MsUntilDisplayed", Rows(400, "12,4"));
        var incompatible = Run("DisplayLatency,MsUntilDisplayed", Rows(400, "97,96"));
        incompatible.Source = source;
        var html = HtmlReport.Build(new ReportData { Session = new TuneSession { Before = [before], After = [incompatible] } });

        Assert.Contains("<td>С начала кадра на ЦП до показа</td><td>12 мс (1 из 1)</td><td>— (0 из 1)</td>", html);
        Assert.Contains("<td>От вызова Present() до показа</td><td>4 мс (1 из 1)</td><td>— (0 из 1)</td>", html);
        Assert.DoesNotContain("97 мс", html);
        Assert.DoesNotContain("96 мс", html);
    }

    [Fact]
    public void CompareUsesFrameTimesAndNeverComparesDifferentDisplayStartingPoints()
    {
        var before = new[]
        {
            Run("DisplayLatency", Rows(400, "48")), Run("DisplayLatency", Rows(400, "48"))
        };
        var after = new[]
        {
            Run("MsUntilDisplayed", Rows(400, "2")), Run("MsUntilDisplayed", Rows(400, "2"))
        };
        var comparer = new Comparer { BootstrapIterations = 16 };

        var comparison = comparer.Compare(before, after);
        Assert.True(comparison.Reliable);
        Assert.Equal(Verdict.NoChange, comparison.Overall);
        Assert.Equal(Metrics.All.Select(m => m.Id), comparison.Metrics.Select(m => m.Metric.Id));
        Assert.All(comparison.Metrics, m => Assert.Equal(Verdict.NoChange, m.Verdict));

        after[0].Source = "ETW";
        comparison = comparer.Compare(before, after);
        Assert.False(comparison.Reliable);
        Assert.Equal(Verdict.Insufficient, comparison.Overall);
        Assert.Contains(comparison.Warnings, w => w.Contains("источник данных"));
    }

    [Fact]
    public void TypedValueWithoutHeaderEvidenceDoesNotEnterHtmlReporting()
    {
        var run = Run("DisplayLatency", Rows(400, "48"));
        run.PresentMonDisplayColumns = null;
        var html = HtmlReport.Build(new ReportData { Session = new TuneSession { Before = [run] } });
        Assert.DoesNotContain("С начала кадра на ЦП до показа", html);
        Assert.DoesNotContain("48 мс", html);
    }

    [Fact]
    public void ReportKeepsBeforeAndAfterInSeparateRows_AndSharingOmitsBoth()
    {
        var session = new TuneSession
        {
            Before = [Run("DisplayLatency", Rows(400, "12"))],
            After = [Run("MsUntilDisplayed", Rows(400, "4"))],
        };
        var original = OptiJson.Serialize(session);
        var reopened = OptiJson.Deserialize<TuneSession>(original);
        var html = HtmlReport.Build(new ReportData { Session = reopened });
        Assert.Contains("<td>С начала кадра на ЦП до показа</td><td>12 мс (1 из 1)</td><td>— (0 из 1)</td>", html);
        Assert.Contains("<td>От вызова Present() до показа</td><td>— (0 из 1)</td><td>4 мс (1 из 1)</td>", html);

        var shared = HtmlReport.Build(new ReportData { Session = session, RedactPersonalData = true });
        Assert.DoesNotContain("С начала кадра на ЦП до показа", shared);
        Assert.DoesNotContain("От вызова Present() до показа", shared);
        Assert.Equal(original, OptiJson.Serialize(session));
    }
}
