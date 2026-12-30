using Opti.Core.Json;
using Opti.Measure.Stats;
using Opti.Native;
using Opti.ViewModels;
using Opti.Workflow.Measuring;

namespace Opti.Tests;

// Только перегрузка Sample с фиктивными ответами. Системные средства и WMI не вызываются.
#pragma warning disable CA1416
public sealed class ThrottleProbeEvidenceTests
{
    private static void Low(ThrottleProbe probe) => probe.Sample(() => false, () => [(45u, 85ul)]);

    [Fact]
    public void ProductionCpuOnlySamplingDoesNotClaimNegativeGpuThermalEvidence()
    {
        var probe = new ThrottleProbe();
        Assert.Null(probe.GpuThermalObserved);
        probe.SampleCpuOnly(() => [(45, 85)]);
        Assert.Null(probe.GpuThermalObserved);
        Assert.False(probe.Throttled);
        Assert.Null(probe.Reason);
        probe.SampleCpuOnly(() => [(45, 85)]);
        Assert.Null(probe.GpuThermalObserved);
        Assert.False(probe.Throttled);
        Assert.Equal("Windows: в двух замерах подряд производительность ЦП ниже 60 % номинала, полезная работа ЦП выше 70 % номинальной мощности (% Processor Utility, не доля занятого времени). Причина не установлена", probe.Reason);
        Assert.DoesNotContain("троттлинг", probe.Reason);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("timeout")]
    [InlineData("interrupted")]
    [InlineData("duplicate")]
    [InlineData("missing-performance")]
    [InlineData("missing-utility")]
    [InlineData("bad-type")]
    [InlineData("invalid")]
    [InlineData("nonfinite")]
    [InlineData("zero")]
    [InlineData("performance-boundary")]
    [InlineData("utility-boundary")]
    public void UnconfirmedPoll_BreaksTheSequenceOfLowReadings(string fault)
    {
        static IEnumerable<(object?, object?)> Interrupted()
        {
            yield return (48, 93);
            throw new InvalidOperationException("неполный опрос");
        }

        var probe = new ThrottleProbe();
        Low(probe);
        Assert.Null(probe.Reason);
        probe.Sample(() => false, () => fault switch
        {
            "empty" => [],
            "timeout" => throw new TimeoutException(),
            "interrupted" => Interrupted(),
            "duplicate" => [(40, 94), (40, 94)],
            "missing-performance" => [(null, 98)],
            "missing-utility" => [(30, null)],
            "bad-type" => [(true, 98)],
            "invalid" => [("n/a", 98)],
            "nonfinite" => [(30, double.PositiveInfinity)],
            "zero" => [(0, 98)],
            "performance-boundary" => [(60, 98)],
            "utility-boundary" => [(35, 70)],
            _ => throw new ArgumentOutOfRangeException(nameof(fault)),
        });
        Assert.Null(probe.Reason);
        Low(probe);
        Assert.Null(probe.Reason);
        Low(probe);
        Assert.NotNull(probe.Reason);
    }

    [Fact]
    public void DuplicateRowsInOnePoll_AreNotTwoIndependentObservations()
    {
        var probe = new ThrottleProbe();
        probe.Sample(() => false, () => [(55, 80), (54, 89)]);
        Assert.Null(probe.Reason);
        Assert.False(probe.Throttled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExplicitGpuFlag_IsRetainedAndNeverReplacedByCpuEvidence(bool gpuFirst)
    {
        var probe = new ThrottleProbe();
        void Gpu() => probe.Sample(() => ToolParsers.ParseNvidiaThrottleActive("Not Active, Active"),
            () => throw new TimeoutException());
        if (gpuFirst) Gpu();
        Low(probe);
        Low(probe);
        if (!gpuFirst) Gpu();
        probe.Sample(() => throw new InvalidOperationException(), () => []);
        Assert.True(probe.Throttled);
        Assert.True(probe.GpuThermalObserved == true);
        Assert.Contains("nvidia-smi", probe.Reason);
        Assert.Contains("GPU", probe.Reason);
    }

    [Fact]
    public void SustainedCpuSignal_StillWithholdsFpsVerdictWithoutThermalDiagnosis()
    {
        var probe = new ThrottleProbe();
        probe.Sample(() => throw new InvalidOperationException(), () => [(59, 71)]);
        Assert.Null(probe.Reason);
        Low(probe);
        // После последующего восстановления предупреждение за этот прогон сохраняется.
        probe.Sample(() => false, () => [(100, 30)]);
        Assert.False(probe.Throttled);
        Assert.Contains("ЦП", probe.Reason);
        Assert.DoesNotContain("троттлинг", probe.Reason);

        static MeasurementRun Run(int ms, ThrottleProbe observation)
        {
            var stamps = Enumerable.Range(0, 10_000 / ms + 1).Select(i => (double)i * ms).ToArray();
            var run = GameCaptureEvidence.FromEtw(new("игра", 10, 0, "game"), new(42, "game", stamps.Length), stamps,
                (name, scene) => new() { ProcessName = name, Scenario = scene, OnAcPower = true });
            // Те же два поля, которые сохраняют исполнители ETW, PresentMon и Opti.Bench.
            run.ThermalThrottled = observation.Throttled;
            if (observation.Reason is not null) run.Warnings.Add(observation.Reason);
            return OptiJson.Deserialize<MeasurementRun>(OptiJson.Serialize(run));
        }

        var clean = new ThrottleProbe();
        var affected = Run(10, probe);
        Assert.False(affected.ThermalThrottled);
        Assert.False(affected.IsReliable);
        Assert.Equal(probe.Reason, new RunSummary(affected).Warning);
        Assert.NotEmpty(Comparer.CheckSeries([Run(10, clean), affected], "B"));
        var comparer = new Comparer { BootstrapIterations = 20 };
        var baseline = new[] { Run(20, clean), Run(20, clean) };
        Assert.Equal(Verdict.Better, comparer.Compare(baseline, [Run(10, clean), Run(10, clean)]).Overall);
        var result = comparer.Compare(baseline, [Run(10, clean), Run(10, clean), affected]);
        Assert.Equal(Verdict.Insufficient, result.Overall);
        Assert.Contains(result.Warnings, w => w.Contains("ЦП"));
        Assert.DoesNotContain(result.Warnings, w => w.Contains("троттлинг"));
    }
}
#pragma warning restore CA1416
