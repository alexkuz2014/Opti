using Opti.Core.Json;
using Opti.Measure.Stats;

namespace Opti.Tests;

/// <summary>Offline P5 fixture only. Its windows and provenance are invented for the test, not captured from a machine.</summary>
public sealed class CompareReproducibilityTests
{
    private const int DurationMs = 12_000;
    private const string FixtureClock = "synthetic-monotonic-clock";
    private static readonly DateTimeOffset Epoch = new(2031, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly RunConditions Conditions = new()
    {
        ProcessName = "Opti.Bench", Scenario = "fixture route", RequestedDurationSec = 12, WarmupSec = 0,
        Width = 1920, Height = 1080, RefreshHz = 60, DisplayDevice = "fixture-display",
        OnAcPower = true, PowerScheme = "fixture-power",
    };

    private sealed record FixtureWindow(string? Id, bool After, string? Clock, long? StartMs, long? EndMs, MeasurementRun Run);

    private static FixtureWindow[] MakeManifest(bool mixed = false) => Enumerable.Range(0, 6).Select(index =>
    {
        bool after = index >= 3;
        int jitter = index % 3 + 1;
        var start = index * (DurationMs + 1_000L);
        int central = after ? 15 : 20;
        // Independent buffers; exact 12-second frame-time sums with differing per-run shapes.
        List<double> frames = after && mixed
            // Faster mean but consistently worse tail: 48 cycles, each with a total of 250 ms.
            ? Enumerable.Range(0, 48).SelectMany(_ => new[] { 10d - jitter, 10d + jitter }
                .Concat(Enumerable.Repeat(10d, 17)).Append(60d)).ToList()
            : Enumerable.Range(0, DurationMs / (2 * central))
                .SelectMany(_ => new[] { (double)(central - jitter), central + jitter }).ToList();
        string id = $"synthetic-window-{index + 1}";
        return new FixtureWindow(id, after, FixtureClock, start, start + DurationMs, new MeasurementRun
        {
            Label = id, StartedAt = Epoch.AddMilliseconds(start), FrameTimesMs = frames,
            Source = "Opti.Bench", Conditions = Conditions,
        });
    }).ToArray();

    // This is a gate for the test fixture, NOT a method of establishing independent native runs.
    // Missing geometry or repeated identity cannot be promoted just by giving the comparer six rows.
    private static bool HasDistinctFixtureWindows(IReadOnlyList<FixtureWindow> manifest)
    {
        if (manifest.Count != 6) return false;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        long previousEnd = 0;
        for (int i = 0; i < manifest.Count; i++)
        {
            var row = manifest[i];
            if (string.IsNullOrWhiteSpace(row.Id) || !ids.Add(row.Id) || row.After != (i >= 3)
                || row.Clock != FixtureClock || row.StartMs is not long start || row.EndMs is not long end
                || start < previousEnd || end <= start || end > 90_000 || end - start != DurationMs
                || row.Run.StartedAt != Epoch.AddMilliseconds(start)) return false;
            previousEnd = end;
        }
        return true;
    }

    private static ComparisonResult? CompareFixture(FixtureWindow[] manifest)
    {
        if (!HasDistinctFixtureWindows(manifest)) return null;
        return new Comparer { Seed = 12345, BlockMs = 1_000, BootstrapIterations = 128 }.Compare(
            manifest.Where(row => !row.After).Select(row => row.Run).ToArray(),
            manifest.Where(row => row.After).Select(row => row.Run).ToArray());
    }

    [Theory]
    [InlineData(false, Verdict.Better)]
    [InlineData(true, Verdict.Worse)]
    public void FullNumericalResultRepeatsOnFreshComparerAndSerializedManifest(bool mixed, Verdict expected)
    {
        var manifest = MakeManifest(mixed);
        Assert.True(HasDistinctFixtureWindows(manifest));
        Assert.All(manifest, row =>
        {
            Assert.Equal(Conditions, row.Run.Conditions);
            Assert.Equal("Opti.Bench", row.Run.Source);
            Assert.Equal(DurationMs / 1000d, row.Run.DurationSec);
            Assert.True(row.Run.IsReliable);
        });
        var original = OptiJson.Serialize(manifest);
        var first = Assert.IsType<ComparisonResult>(CompareFixture(manifest));
        Assert.True(first.Reliable);
        Assert.Empty(first.Warnings);
        Assert.Equal(expected, first.Overall);
        Assert.Equal(Verdict.Better, first.Metrics.Single(m => m.Metric.Id == MetricId.AvgFps).Verdict);
        Assert.Equal(expected, first.Metrics.Single(m => m.Metric.Id == MetricId.Low1Fps).Verdict);
        Assert.Equal(expected, first.Metrics.Single(m => m.Metric.Id == MetricId.FrameTimeP99).Verdict);

        // The slow-tail case tests that a better mean cannot overrule a repeatably worse key metric.
        AssertSameResult(first, Assert.IsType<ComparisonResult>(CompareFixture(manifest)));
        Assert.Equal(original, OptiJson.Serialize(manifest));
        var reloaded = OptiJson.Deserialize<FixtureWindow[]>(original);
        Assert.Equal(original, OptiJson.Serialize(reloaded));
        AssertSameResult(first, Assert.IsType<ComparisonResult>(CompareFixture(reloaded)));
        Assert.Equal(original, OptiJson.Serialize(reloaded));
    }

    private static void AssertSameResult(ComparisonResult expected, ComparisonResult actual)
    {
        Assert.Equal(expected.Reliable, actual.Reliable);
        Assert.Equal(expected.Overall, actual.Overall);
        Assert.Equal(expected.Warnings, actual.Warnings);
        Assert.Equal(Metrics.All.Count, actual.Metrics.Count);
        Assert.Equal(expected.Metrics.Count, actual.Metrics.Count);
        foreach (var (a, b) in expected.Metrics.Zip(actual.Metrics))
        {
            Assert.Equal(a.Metric, b.Metric);
            Assert.Equal(a.Before, b.Before);
            Assert.Equal(a.After, b.After);
            Assert.Equal(a.BeforeCi, b.BeforeCi);
            Assert.Equal(a.AfterCi, b.AfterCi);
            Assert.Equal(a.BeforeRuns, b.BeforeRuns);
            Assert.Equal(a.AfterRuns, b.AfterRuns);
            Assert.Equal(a.RunSpread, b.RunSpread);
            Assert.Equal(a.DeltaPercent, b.DeltaPercent);
            Assert.Equal(a.Verdict, b.Verdict);
        }
    }

    [Theory]
    [InlineData("duplicate-id")]
    [InlineData("overlap")]
    [InlineData("unknown-id")]
    [InlineData("unknown-clock")]
    [InlineData("different-clock")]
    [InlineData("unknown-window")]
    [InlineData("wrong-phase")]
    public void UnverifiedFixtureIndependenceDoesNotReachNumericalComparison(string issue)
    {
        var manifest = MakeManifest();
        var row = manifest[3];
        var overlappingStart = manifest[2].EndMs!.Value - 1;
        manifest[3] = issue switch
        {
            "duplicate-id" => row with { Id = manifest[0].Id },
            "overlap" => row with { StartMs = overlappingStart, EndMs = overlappingStart + DurationMs,
                Run = CopyRun(row.Run, startedAt: Epoch.AddMilliseconds(overlappingStart)) },
            "unknown-id" => row with { Id = null },
            "unknown-clock" => row with { Clock = null },
            "different-clock" => row with { Clock = "unrelated-fixture-clock" },
            "unknown-window" => row with { EndMs = null },
            "wrong-phase" => row with { After = false },
            _ => throw new ArgumentOutOfRangeException(nameof(issue)),
        };
        Assert.False(HasDistinctFixtureWindows(manifest));
        Assert.Null(CompareFixture(manifest));
    }

    [Theory]
    [InlineData("unsupported-source", "источник")]
    [InlineData("changed-scenario", "сценарий")]
    [InlineData("unknown-coverage", "покрытие")]
    [InlineData("short-duration", "длительность")]
    public void ValidFixtureGeometryDoesNotOverrideMissingEvidence(string issue, string warning)
    {
        var manifest = MakeManifest();
        var row = manifest[3];
        switch (issue)
        {
            case "unsupported-source":
                foreach (var item in manifest) item.Run.Source = "unverified fixture source";
                break;
            case "changed-scenario":
                manifest[3] = row with { Run = CopyRun(row.Run, conditions: Conditions with { Scenario = "different route" }) };
                break;
            case "unknown-coverage":
                row.Run.Warnings.Add("Синтетическое покрытие не подтверждено.");
                break;
            case "short-duration":
                row.Run.FrameTimesMs.RemoveRange(0, row.Run.FrameTimesMs.Count / 4);
                break;
        }
        Assert.True(HasDistinctFixtureWindows(manifest));
        var result = Assert.IsType<ComparisonResult>(CompareFixture(manifest));
        Assert.False(result.Reliable);
        Assert.Equal(Verdict.Insufficient, result.Overall);
        Assert.All(result.Metrics, m => Assert.Equal(Verdict.Insufficient, m.Verdict));
        Assert.Contains(result.Warnings, w => w.Contains(warning, StringComparison.OrdinalIgnoreCase));
        AssertSameResult(result, Assert.IsType<ComparisonResult>(CompareFixture(OptiJson.Deserialize<FixtureWindow[]>(OptiJson.Serialize(manifest)))));
    }

    private static MeasurementRun CopyRun(MeasurementRun run, DateTimeOffset? startedAt = null, RunConditions? conditions = null) => new()
    {
        Label = run.Label, Source = run.Source, StartedAt = startedAt ?? run.StartedAt, Conditions = conditions ?? run.Conditions,
        FrameTimesMs = run.FrameTimesMs.ToList(), Warnings = run.Warnings.ToList(),
    };
}
