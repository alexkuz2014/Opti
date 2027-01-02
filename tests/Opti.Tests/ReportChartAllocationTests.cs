using System.Collections;
using System.Diagnostics;
using Opti.Measure.Stats;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;
using Xunit.Abstractions;

namespace Opti.Tests;

public sealed class ReportChartAllocationTests(ITestOutputHelper output)
{
    private static (string FrameTime, string Distribution) Separate(IReadOnlyList<ChartSeries> series) =>
        (SvgCharts.FrameTimeLines(series), SvgCharts.Histogram(series));

    private sealed class CountingFrames(double[] values) : IReadOnlyList<double>
    {
        public int Enumerations { get; set; }
        public int Count => values.Length;
        public double this[int index] => values[index];
        public IEnumerator<double> GetEnumerator()
        {
            Enumerations++;
            return ((IEnumerable<double>)values).GetEnumerator();
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void PairedChartsPreserveEmptySingleAndVariedExactSvgAndSourceOrder()
    {
        IReadOnlyList<ChartSeries>[] variants =
        [
            [],
            [new("empty", "--before", [])],
            [new("single <marker>", "--before", [16])],
            [new("flat", "--before", Enumerable.Repeat(16d, 1500).ToArray())],
            [new("before <marker>", "--before", [16, 8, 400, 16, 11]), new("after", "--after", [33, 5, 5, 10])],
        ];
        foreach (var series in variants)
        {
            var original = series.Select(s => s.FrameTimesMs.ToArray()).ToArray();
            Assert.Equal(Separate(series), SvgCharts.RenderBoth(series));
            for (int i = 0; i < original.Length; i++) Assert.Equal(original[i], series[i].FrameTimesMs);
        }
    }

    [Fact]
    public void PairedChartsReuseOneActualFullFrameEnumerationAndKeepPeaks()
    {
        var raw = Enumerable.Repeat(16d, 4096).ToArray();
        raw[1923] = 120;
        var frames = new CountingFrames(raw);
        ChartSeries[] series = [new("peak", "--before", frames)];
        var expected = Separate(series);
        int prior = frames.Enumerations;
        frames.Enumerations = 0;
        var actual = SvgCharts.RenderBoth(series);
        Assert.Equal(expected, actual);
        Assert.Equal(prior - 1, frames.Enumerations);
        Assert.Contains(SvgCharts.Decimate(raw, 900), point => point.Ms == 120);
        Assert.Equal(120, raw[1923]);
    }

    [Fact]
    public void FullReportUsesExactPairedSvgWithUnchangedShortReportPrivacy()
    {
        var before = new MeasurementRun { Label = "before <marker>", FrameTimesMs = [16, 8, 120, 25], Source = "Opti.Bench" };
        var after = new MeasurementRun { Label = "after", FrameTimesMs = [8, 10, 15, 20], Source = "Opti.Bench" };
        var session = new TuneSession { Before = [before], After = [after], Notes = ["private chart marker"] };
        var expected = Separate([new("До: " + before.Label, "--before", before.FrameTimesMs), new("После: " + after.Label, "--after", after.FrameTimesMs)]);
        string full = HtmlReport.Build(new ReportData { Session = session });
        Assert.Contains(expected.FrameTime, full);
        Assert.Contains(expected.Distribution, full);
        Assert.DoesNotContain("<marker>", full);
        string shortCopy = HtmlReport.Build(new ReportData { Session = session, RedactPersonalData = true });
        Assert.DoesNotContain("private chart marker", shortCopy);
        Assert.DoesNotContain("<marker>", shortCopy);
    }

    private static (long Bytes, double Milliseconds, (string FrameTime, string Distribution) Svg) Measure(
        IReadOnlyList<ChartSeries> series, Func<IReadOnlyList<ChartSeries>, (string FrameTime, string Distribution)> render)
    {
        long startBytes = GC.GetAllocatedBytesForCurrentThread();
        long started = Stopwatch.GetTimestamp();
        var svg = render(series);
        double elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        long bytes = GC.GetAllocatedBytesForCurrentThread() - startBytes;
        return (bytes, elapsed, svg);
    }

    [Fact]
    public void ActualLongReportChartPairAllocatesLessWithoutChangingAnyRenderedByte()
    {
        const int framesPerRun = 100_000;
        var random = new Random(932);
        var before = Enumerable.Range(0, framesPerRun).Select(i => i % 997 == 0 ? 115d : 10d + random.NextDouble() * 9).ToArray();
        var after = Enumerable.Range(0, framesPerRun).Select(i => i % 871 == 0 ? 65d : 8d + random.NextDouble() * 11).ToArray();
        ChartSeries[] series = [new("before", "--before", before), new("after", "--after", after)];
        var expected = Separate(series); // warm both code paths and formatting before measurement
        Assert.Equal(expected, SvgCharts.RenderBoth(series));

        // Actual same-thread managed allocations, not live working set/OS RAM.
        // Observe wall duration too but do not gate on timing on a shared runner.
        for (int i = 0; i < 3; i++)
        {
            var oldPath = Measure(series, Separate);
            var newPath = Measure(series, SvgCharts.RenderBoth);
            Assert.Equal(expected, oldPath.Svg);
            Assert.Equal(expected, newPath.Svg);
            Assert.True(oldPath.Bytes - newPath.Bytes >= 1_500_000);
            output.WriteLine(FormattableString.Invariant(
                $"REPORT_CHART_PAIR frames={2 * framesPerRun}; separateBytes={oldPath.Bytes}; pairedBytes={newPath.Bytes}; separateMs={oldPath.Milliseconds:F3}; pairedMs={newPath.Milliseconds:F3}; exactSvg=true; osRssClaim=false"));
        }
    }
}
