using System.Net;
using Opti.Core.Json;
using Opti.Measure.Capture;
using Opti.Measure.Stats;
using Opti.Workflow.Measuring;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class ReportPresentationCoverageTests
{
    private const string Flip = "Hardware: Independent Flip";
    private const string Composed = "Composed: Flip";

    private static MeasurementRun Run(string? mode = null, double? pc = null, double? display = null, int count = 400) => new()
    {
        Label = "тест",
        Source = "PresentMon",
        FrameTimesMs = Enumerable.Repeat(10d, count).ToList(),
        PresentModes = mode is null ? new() : new() { [mode] = count },
        AvgPcLatencyMs = pc,
        AvgFrameStartToDisplayMs = display,
        PresentMonDisplayColumns = display is null ? null : new(DisplayLatency: true, MsUntilDisplayed: false),
    };

    private static string Page(TuneSession session, bool share = false) =>
        HtmlReport.Build(new ReportData { Session = session, RedactPersonalData = share });

    [Fact]
    public void CompleteModeSharesUseFrames_LatencyUsesRunMeans_NotAClaimOfLowerInputLag()
    {
        var session = new TuneSession
        {
            Before = [Run(Flip, 10, 6), Run(Composed, 22, 10, 800)],
            After = [Run(Flip, 8, 5), Run(Flip, 12, 9)],
        };
        string html = Page(session);
        Assert.Contains("до — 2 из 2; после — 2 из 2", html);
        Assert.Contains($"<td>{Flip}</td><td>33,3 %</td><td>100 %</td>", html);
        Assert.Contains($"<td>{Composed}</td><td>66,7 %</td><td>0 %</td>", html);
        Assert.Contains("<td>Оценка задержки ПК</td><td>16 мс (2 из 2)</td><td>10 мс (2 из 2)</td>", html);
        Assert.Contains("<td>С начала кадра на ЦП до показа</td><td>8 мс (2 из 2)</td><td>7 мс (2 из 2)</td>", html);
        Assert.Contains("нельзя определить задержку ввода", html);
        Assert.DoesNotContain("минимальная задержка", html);
        Assert.DoesNotContain("16 →", html);
    }

    [Fact]
    public void PartialModesAreExplicitlyScoped_MissingLatencyIsNotACompleteMean()
    {
        var session = new TuneSession
        {
            Before = [Run(Flip, 75, 3), Run(null, null, 5)],
            After = [Run(Composed, 8, 28), Run(Composed, 12)],
        };
        string html = Page(session);
        Assert.Contains("до — 1 из 2; после — 2 из 2", html);
        Assert.Contains("не по всей серии", html);
        Assert.Contains($"<td>{Flip}</td><td>100 %</td><td>0 %</td>", html);
        Assert.Contains($"<td>{Composed}</td><td>—</td><td>100 %</td>", html);
        Assert.Contains("<td>Оценка задержки ПК</td><td>— (1 из 2)</td><td>10 мс (2 из 2)</td>", html);
        Assert.Contains("<td>С начала кадра на ЦП до показа</td><td>4 мс (2 из 2)</td><td>— (1 из 2)</td>", html);
        Assert.DoesNotContain("75 мс", html);
        Assert.DoesNotContain("28 мс", html);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(0)]
    [InlineData(-2)]
    public void LatencyWithoutModes_IsIndependentAndNonpositiveOrNonfiniteRowsDoNotCount(double invalid)
    {
        var session = new TuneSession { Before = [Run(pc: invalid), Run(pc: 8)], After = [Run(pc: 9)] };
        string html = Page(session);
        Assert.DoesNotContain("Режим вывода кадров", html);
        Assert.Contains("<td>Оценка задержки ПК</td><td>— (1 из 2)</td><td>9 мс (1 из 1)</td>", html);
        Assert.DoesNotContain("С начала кадра на ЦП до показа", html);
        Assert.DoesNotContain("NaN", html);
        Assert.DoesNotContain("Infinity", html);
    }

    [Fact]
    public void BadCountsIncludingOldWarmupAndDamagedFrames_CannotInventACompleteDistribution()
    {
        var excess = Run("Warmup");
        excess.PresentModes["Warmup"] = 500;
        var corrupt = Run();
        corrupt.PresentModes = new() { ["Broken"] = int.MaxValue, ["Overflow"] = int.MaxValue };
        var negative = Run();
        negative.PresentModes = new() { ["Negative"] = -1, ["Positive"] = 401 };
        var damaged = Run("Damaged", 65);
        damaged.FrameTimesMs[4] = double.NaN;
        string html = Page(new TuneSession { Before = [excess, corrupt, negative, Run("NA"), damaged], After = [Run(Flip, 11)] });

        Assert.Contains("до — 0 из 5; после — 1 из 1", html);
        Assert.Contains($"<td>{Flip}</td><td>—</td><td>100 %</td>", html);
        Assert.Contains("<td>Оценка задержки ПК</td><td>— (0 из 5)</td><td>11 мс (1 из 1)</td>", html);
        foreach (var name in new[] { "Warmup", "Broken", "Negative", "NA", "Damaged" })
            Assert.DoesNotContain($"<td>{name}</td>", html);
    }

    [Fact]
    public void RareObservedModes_AreNotRoundedToZeroOrOneHundredPercent()
    {
        var run = Run(count: 2000);
        run.PresentModes[Flip] = 1;
        run.PresentModes[Composed] = 1999;
        string html = Page(new TuneSession { Before = [run] });
        Assert.Contains($"<td>{Flip}</td><td>&lt;0,1 %</td>", html);
        Assert.Contains($"<td>{Composed}</td><td>&gt;99,9 %</td>", html);
    }

    [Fact]
    public void LocalModeNamesAreEscapedAndSharingCopyNeverReceivesOptionalFields()
    {
        const string mode = @"C:\Users\FakeUserZX\<img src=x> & test";
        var session = new TuneSession { Before = [Run(mode, 31415.9, 28317.1)] };
        var original = OptiJson.Serialize(session);
        string local = Page(session);
        Assert.Contains(WebUtility.HtmlEncode(mode), local);
        Assert.DoesNotContain("<img src=x>", local);
        Assert.Contains("31415,9 мс", local);
        Assert.Contains("28317,1 мс", local);

        string shared = Uri.UnescapeDataString(WebUtility.HtmlDecode(Page(session, true)));
        foreach (var marker in new[] { "FakeUserZX", "src=x", "31415", "28317", "Режим вывода кадров", "Оценка задержки ПК" })
            Assert.DoesNotContain(marker, shared);
        Assert.Equal(original, OptiJson.Serialize(session));
    }

    [Fact]
    public void CsvWithOneIncompleteRun_DoesNotTurnIntoAClaimAboutTheWholePhase()
    {
        static MeasurementRun Recorded(string last)
        {
            const string header = "Application,ProcessID,MsBetweenPresents,PresentMode,MsPCLatency,DisplayLatency\n";
            var csv = header + string.Concat(Enumerable.Repeat($"fixture.exe,42,10,{Composed},111,222\n", 100)) +
                string.Concat(Enumerable.Repeat($"fixture.exe,42,10,{Flip},12,7\n", 399)) + $"fixture.exe,42,10,{last}\n";
            return GameCaptureEvidence.FromPresentMon(new MeasureRequest("тест", 4, 1, "fixture", "повтор"),
                PresentMonCsv.Parse(new StringReader(csv)),
                (name, scene) => new RunConditions { ProcessName = name, Scenario = scene, OnAcPower = true });
        }

        string html = Page(new TuneSession { Before = [Recorded($"{Flip},12,7"), Recorded("NA,NA,7")] });
        Assert.Contains("до — 1 из 2; после — нет прогонов", html);
        Assert.Contains($"<td>{Flip}</td><td>100 %</td><td>—</td>", html);
        Assert.DoesNotContain($"<td>{Composed}</td>", html);
        Assert.Contains("<td>Оценка задержки ПК</td><td>— (1 из 2)</td><td>—</td>", html);
        Assert.Contains("<td>С начала кадра на ЦП до показа</td><td>7 мс (2 из 2)</td><td>—</td>", html);
    }
}
