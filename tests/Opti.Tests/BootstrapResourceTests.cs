using Opti.Measure.Stats;

namespace Opti.Tests;

public class BootstrapResourceTests
{
    private static MeasurementRun Run(int n, int phase) => new()
    {
        Label = $"r{phase}",
        FrameTimesMs = Enumerable.Range(0, n)
            .Select(i => 6.25 + (i * 37 + phase) % 23 * 0.125 + ((i * 11 + phase) % 61 == 0 ? 31.5 : 0))
            .ToList(),
    };

    [Fact]
    public void RaggedBlocks_KeepOriginalMetricsAndBothConfidenceBounds()
    {
        var runs = new[] { Run(717, 1), Run(293, 3) };
        var original = runs.Select(r => r.FrameTimesMs.ToArray()).ToArray();
        var c = new Comparer { BootstrapIterations = 67, BlockMs = 113, Seed = 12345 };
        var intervals = c.BootstrapAll(runs);
        var points = Metrics.ComputeAll(runs[0].FrameTimesMs);

        // Эталон из версии, копировавшей каждую выборку. Длины блоков и последнего хвоста различаются.
        (MetricId Metric, double Point, double Low, double High)[] expected =
        [
            (MetricId.AvgFps, 122.67157124831583, 119.06701541266976, 125.19925070787744),
            (MetricId.Low1Fps, 25.256511444356747, 24.94262007067383, 25.63774781854421),
            (MetricId.Low01Fps, 24.76780185758514, 24.76780185758514, 25.039123630672925),
            (MetricId.FrameTimeMedian, 7.625, 7.625, 7.625),
            (MetricId.FrameTimeP95, 9, 8.915625, 9),
            (MetricId.FrameTimeP99, 38.46000000000001, 37.996125000000006, 39.83337500000001),
            (MetricId.FrameTimeStdDev, 4.1201218703889015, 3.4899758371807534, 5.002967919139259),
        ];
        Assert.Equal(expected.Length, intervals.Count);
        foreach (var (metric, point, low, high) in expected)
        {
            Assert.Equal(point, points[metric]);
            Assert.Equal(new ConfidenceInterval(low, high), intervals[metric]);
        }
        for (int i = 0; i < runs.Length; i++) Assert.Equal(original[i], runs[i].FrameTimesMs);
    }

    [Fact]
    public void Bootstrap_DoesNotAllocateAFullFrameArrayPerIteration()
    {
        var runs = new[] { Run(6000, 1), Run(6001, 3) };
        var c = new Comparer { BootstrapIterations = 128 };
        _ = new Comparer { BootstrapIterations = 2 }.BootstrapAll(runs); // прогрев
        long start = GC.GetAllocatedBytesForCurrentThread();
        var intervals = c.BootstrapAll(runs);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Equal(Metrics.All.Count, intervals.Count);

        // С запасом для служебных массивов и различий сред выполнения. Не оценивает время или пиковую память.
        long oneArrayPerIteration = (long)runs.Sum(r => r.FrameTimesMs.Count) * sizeof(double) * c.BootstrapIterations;
        Assert.True(allocated < oneArrayPerIteration / 8, $"Выделено {allocated} байт при {c.BootstrapIterations} итерациях.");
    }
}
