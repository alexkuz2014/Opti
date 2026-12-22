using Opti.Measure.Stats;

namespace Opti.Tests;

public sealed class BenchPresentationWarningTests
{
    [Fact]
    public void NoTearingRequestDoesNotProveAnFpsCapButStillBlocksComparison()
    {
        // Проверяем предупреждение хоста без запуска Win32/D3D, как в SyntheticRunnerLifecycleTests.
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "src", "Opti.Bench", "BenchProgram.cs")))
            root = root.Parent;
        Assert.NotNull(root);
        var lines = File.ReadLines(Path.Combine(root.FullName, "src", "Opti.Bench", "BenchProgram.cs"));
        var line = Assert.Single(lines, l => l.TrimStart().StartsWith("if (!renderer.Tearing) run.Warnings.Add(", StringComparison.Ordinal));
        var warning = line.Split('"')[1];
        Assert.Contains("не запрашивал", warning);
        Assert.Contains("AllowTearing", warning);
        Assert.Contains("нельзя определить", warning);
        Assert.DoesNotContain("не поддерживает", warning);
        Assert.DoesNotContain("FPS ограничен", warning);

        static MeasurementRun Run(string label, int ms) => new()
        {
            Label = label, Source = "Opti.Bench",
            Conditions = new() { ProcessName = "Opti.Bench", RequestedDurationSec = 8, WarmupSec = 0, OnAcPower = true },
            FrameTimesMs = Enumerable.Repeat((double)ms, 8000 / ms).ToList(),
        };
        var before = new[] { Run("до 1", 20), Run("до 2", 20) };
        var after = new[] { Run("после 1", 10), Run("после 2", 10) };
        var comparer = new Comparer { BootstrapIterations = 25 };
        Assert.Equal(Verdict.Better, comparer.Compare(before, after).Overall);

        after[0].Warnings.Add(warning);
        Assert.False(after[0].IsReliable);
        var result = comparer.Compare(before, after);
        Assert.Equal(Verdict.Insufficient, result.Overall);
        Assert.Contains(result.Warnings, w => w.Contains(warning));
        Assert.All(result.Metrics, m => Assert.Single(m.AfterRuns));
    }
}
