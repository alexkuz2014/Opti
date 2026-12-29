using System.Text;
using System.Text.Json;
using Opti.Workflow.Dev;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Stutter;

namespace Opti.Tests;

/// <summary>Invented counters passed directly to the pure projection. No native sampling, demo run or Windows service.</summary>
public sealed class DevShareMonitoringTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 28, 12, 0, 0, TimeSpan.FromHours(1));
    private static readonly DateTimeOffset End = Start.AddSeconds(101);
    private static readonly DateTimeOffset Created = End.AddSeconds(1);
    private static MonitoringResult Cancelled(params MonitoringMetricSummary[] rows) => new(
        MonitoringDuration.Minutes5, Start, End, TimeSpan.FromSeconds(100.2), TimeSpan.FromSeconds(5),
        60, 18, 2, true, rows);
    private static MonitoringMetricSummary Cpu() => new(MonitoringMetric.CpuPercent, MonitoringAvailability.Partial,
        12, 2, 1, 3, 0, 25, 99.3, 20);
    private static MonitoringMetricSummary Gpu() => new(MonitoringMetric.GpuUtilizationPercent, MonitoringAvailability.Unavailable,
        0, 18, 0, 0, null, null, null, 0);
    private static DevShareReport Report(MonitoringResult? result = null, DevShareSections sections = DevShareSections.All,
        DevShareStage stage = DevShareStage.MonitoringCompleted) => DevShareReport.Build(null, DevShareBuildIdentity.Unknown,
        Created, sections: sections, stage: stage, monitoring: result);
    private static JsonElement Read(MonitoringResult result)
    {
        using var doc = JsonDocument.Parse(Report(result).ToJson());
        return doc.RootElement.GetProperty("monitoring").Clone();
    }

    [Fact]
    public void Startup_schema_is_unchanged_and_absent_or_excluded_monitoring_is_omitted()
    {
        using var startup = JsonDocument.Parse(Report(stage: DevShareStage.Startup).ToJson());
        var root = startup.RootElement;
        Assert.Equal("opti.dev.share.v1", root.GetProperty("schema").GetString());
        Assert.Equal("all", root.GetProperty("includedSections").GetString());
        string[] startupKeys = ["schema", "createdAtUtc", "analysisCollectedAtUtc", "stage", "build", "includedSections",
            "hardware", "collectorStatus", "diagnostics", "measurements", "actions", "syntheticDemo", "systemObservation"];
        Assert.Equal(startupKeys.Order(StringComparer.Ordinal), root.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        using var excluded = JsonDocument.Parse(Report(Cancelled(Cpu()), sections: DevShareSections.None).ToJson());
        Assert.False(excluded.RootElement.TryGetProperty("monitoring", out _));
    }

    [Fact]
    public void PortableStartup_DefaultSensitiveSectionsOff_MatchesPreview4SmokeContract()
    {
        using var startup = JsonDocument.Parse(Report(sections: DevShareSections.All & ~DevShareSections.SecurityEvidence, stage: DevShareStage.Startup).ToJson());
        Assert.Equal("hardware, collectorStatus, diagnostics, measurements, actions, syntheticDemo, systemObservation, monitoring, reliabilityEvidence, browserMemory, adaptive, workloadResources, uiIssues, resumeTasks, gpuResources", startup.RootElement.GetProperty("includedSections").GetString());
        Assert.False(startup.RootElement.TryGetProperty("brainObservation", out _));
    }

    [Fact]
    public void Stopped_receipt_keeps_monotonic_time_actual_slots_coverage_and_null_unavailable_values()
    {
        var rows = new[] { Gpu(), Cpu() };
        var report = Report(Cancelled(rows));
        string frozen = report.ToJson();
        rows[1] = Gpu(); // post-build mutable test fixture cannot alter preview or saved bytes
        Assert.Equal(frozen, report.ToJson());
        using var doc = JsonDocument.Parse(frozen);
        var root = doc.RootElement;
        Assert.Equal("monitoringCompleted", root.GetProperty("stage").GetString());
        Assert.Null(root.GetProperty("syntheticDemo").GetString());
        Assert.Null(root.GetProperty("systemObservation").GetString());
        var mon = root.GetProperty("monitoring");
        Assert.Equal("windowsPassiveSystemCounters", mon.GetProperty("source").GetString());
        Assert.Equal(5, mon.GetProperty("requestedMinutes").GetInt32());
        Assert.Equal(Start.ToUniversalTime(), mon.GetProperty("startedAtUtc").GetDateTimeOffset());
        Assert.Equal(End.ToUniversalTime(), mon.GetProperty("endedAtUtc").GetDateTimeOffset());
        Assert.Equal(100.2, mon.GetProperty("elapsedSeconds").GetDouble());
        Assert.Equal(5, mon.GetProperty("samplingIntervalSeconds").GetInt32());
        Assert.Equal(60, mon.GetProperty("expectedSamples").GetInt32());
        Assert.Equal(18, mon.GetProperty("attemptedSamples").GetInt32());
        Assert.Equal(2, mon.GetProperty("skippedSamples").GetInt32());
        Assert.Equal(40, mon.GetProperty("unscheduledSamples").GetInt32());
        Assert.True(mon.GetProperty("cancelled").GetBoolean());
        Assert.False(mon.GetProperty("targetFrameEvidence").GetBoolean());
        Assert.False(mon.GetProperty("causeEstablished").GetBoolean());
        var cpu = mon.GetProperty("metrics")[0];
        Assert.Equal("cpuPercent", cpu.GetProperty("metric").GetString());
        Assert.Equal("partial", cpu.GetProperty("availability").GetString());
        Assert.Equal(12, cpu.GetProperty("validSamples").GetInt32());
        Assert.Equal(2, cpu.GetProperty("unavailableSamples").GetInt32());
        Assert.Equal(1, cpu.GetProperty("unknownSamples").GetInt32());
        Assert.Equal(3, cpu.GetProperty("failedSamples").GetInt32());
        Assert.Equal(20, cpu.GetProperty("coveragePercent").GetDouble()); // not 12/18, not elapsed time
        Assert.Equal(0, cpu.GetProperty("minimum").GetDouble()); // valid zero is still a measurement
        Assert.Equal(25, cpu.GetProperty("average").GetDouble());
        Assert.Equal(99.3, cpu.GetProperty("maximum").GetDouble());
        var gpu = mon.GetProperty("metrics")[1];
        Assert.Equal("unavailable", gpu.GetProperty("availability").GetString());
        Assert.Equal(0, gpu.GetProperty("validSamples").GetInt32());
        Assert.Equal(18, gpu.GetProperty("unavailableSamples").GetInt32());
        Assert.Equal(0, gpu.GetProperty("coveragePercent").GetDouble());
        foreach (var property in new[] { "minimum", "average", "maximum" })
            Assert.Equal(JsonValueKind.Null, gpu.GetProperty(property).ValueKind);
    }

    [Theory]
    [InlineData(MonitoringDuration.Minutes5, 5, 60)]
    [InlineData(MonitoringDuration.Minutes20, 20, 240)]
    [InlineData(MonitoringDuration.Minutes30, 30, 360)]
    [InlineData(MonitoringDuration.Minutes60, 60, 720)]
    public void All_supported_completed_windows_use_full_planned_sample_counts(MonitoringDuration duration, int minutes, int expected)
    {
        var row = new MonitoringMetricSummary(MonitoringMetric.CpuPercent, MonitoringAvailability.Available,
            expected, 0, 0, 0, 40, 50, 60, 100);
        var result = new MonitoringResult(duration, Created.AddMinutes(-minutes), Created.AddSeconds(-1),
            TimeSpan.FromMinutes(minutes), TimeSpan.FromSeconds(5), expected, expected, 0, false, [row]);
        var mon = Read(result);
        Assert.Equal(minutes, mon.GetProperty("requestedMinutes").GetInt32());
        Assert.Equal(expected, mon.GetProperty("expectedSamples").GetInt32());
        Assert.Equal(expected, mon.GetProperty("attemptedSamples").GetInt32());
        Assert.Equal(0, mon.GetProperty("unscheduledSamples").GetInt32());
        Assert.False(mon.GetProperty("cancelled").GetBoolean());
        Assert.Equal("available", mon.GetProperty("metrics")[0].GetProperty("availability").GetString());
        Assert.Equal(100, mon.GetProperty("metrics")[0].GetProperty("coveragePercent").GetDouble());
    }

    [Fact]
    public void Clock_correction_keeps_monotonic_duration_including_overrun_and_invalid_ledger_is_not_guessed()
    {
        var badClock = Cancelled(Cpu()) with { StartedUtc = End, EndedUtc = Start, Elapsed = TimeSpan.FromMinutes(8) };
        var mon = Read(badClock);
        Assert.Equal(JsonValueKind.Null, mon.GetProperty("startedAtUtc").ValueKind);
        Assert.Equal(JsonValueKind.Null, mon.GetProperty("endedAtUtc").ValueKind);
        Assert.Equal(480, mon.GetProperty("elapsedSeconds").GetDouble());
        Assert.Equal(20, mon.GetProperty("metrics")[0].GetProperty("coveragePercent").GetDouble());
        var inconsistent = Read(Cancelled(Cpu()) with { ExpectedSamples = 360, AttemptedSamples = int.MaxValue, Cancelled = false });
        foreach (var property in new[] { "expectedSamples", "attemptedSamples", "skippedSamples", "unscheduledSamples" })
            Assert.Equal(JsonValueKind.Null, inconsistent.GetProperty(property).ValueKind);
        var row = inconsistent.GetProperty("metrics")[0];
        foreach (var property in new[] { "availability", "validSamples", "failedSamples", "coveragePercent", "minimum", "average", "maximum" })
            Assert.Equal(JsonValueKind.Null, row.GetProperty(property).ValueKind);
        var cadence = Read(Cancelled(Cpu()) with { SamplingInterval = TimeSpan.FromSeconds(1) });
        Assert.Equal(JsonValueKind.Null, cadence.GetProperty("samplingIntervalSeconds").ValueKind);
        Assert.Equal(JsonValueKind.Null, cadence.GetProperty("expectedSamples").ValueKind);
    }

    [Fact]
    public void Numeric_and_duplicate_or_unknown_row_anomalies_never_make_evidence_or_raw_payload()
    {
        var malformed = Cpu() with { Minimum = -1, Average = double.PositiveInfinity, Maximum = double.NaN, CoveragePercent = 100 };
        var unknown = Cpu() with { Metric = (MonitoringMetric)99999 };
        var duplicate = Gpu();
        var mon = Read(Cancelled(malformed, unknown, duplicate, duplicate));
        Assert.Equal(4, mon.GetProperty("reportedMetricRows").GetInt32());
        Assert.Equal(3, mon.GetProperty("omittedMetricRows").GetInt32());
        var row = Assert.Single(mon.GetProperty("metrics").EnumerateArray());
        Assert.Equal(12, row.GetProperty("validSamples").GetInt32());
        foreach (var property in new[] { "coveragePercent", "minimum", "average", "maximum" })
            Assert.Equal(JsonValueKind.Null, row.GetProperty(property).ValueKind);
        Assert.DoesNotContain("99999", mon.GetRawText());
        Assert.DoesNotContain("Infinity", mon.GetRawText());
        Assert.DoesNotContain("NaN", mon.GetRawText());
        var badCounts = Read(Cancelled(Cpu() with { FailedSamples = int.MaxValue, Availability = (MonitoringAvailability)99999 }));
        var missing = badCounts.GetProperty("metrics")[0];
        Assert.Equal(JsonValueKind.Null, missing.GetProperty("availability").ValueKind);
        Assert.Equal(JsonValueKind.Null, missing.GetProperty("failedSamples").ValueKind);
        var beyond = Read(Cancelled(Enumerable.Repeat(Cpu(), 19).ToArray()));
        Assert.True(beyond.GetProperty("inputLimitReached").GetBoolean());
        Assert.Equal(JsonValueKind.Null, beyond.GetProperty("metrics").ValueKind);
    }

    [Fact]
    public void Synthetic_demo_is_a_separate_non_native_section_and_never_implicitly_becomes_monitoring()
    {
        var demo = new AntiStutterLabResult(AntiStutterLabMode.MonitorAll, 100, 0, 0, 0, "PRIVATE", "PRIVATE", "PRIVATE");
        using var report = JsonDocument.Parse(DevShareReport.Build(null, DevShareBuildIdentity.Unknown, Created,
            stage: DevShareStage.SyntheticDemoCompleted, demo: demo).ToJson());
        Assert.False(report.RootElement.TryGetProperty("monitoring", out _));
        Assert.True(report.RootElement.GetProperty("syntheticDemo").GetProperty("synthetic").GetBoolean());
        Assert.False(report.RootElement.GetProperty("syntheticDemo").GetProperty("hasNativeEvidence").GetBoolean());
    }

    [Fact]
    public void One_terminal_receipt_uses_existing_immutable_bounded_portable_publication()
    {
        var report = Report(Cancelled(Cpu(), Gpu()));
        var prepared = DevShareReportFile.Prepare(report);
        Assert.True(prepared.IsReady);
        Assert.InRange(prepared.ByteCount, 1, DevShareReportFile.MaximumBytes);
        var directory = Directory.CreateTempSubdirectory("opti-monitor-report-fixture-");
        try
        {
            var executable = Path.Combine(directory.FullName, "Opti.Dev.exe");
            File.WriteAllText(executable, "text test fixture only, never executed");
            var saved = prepared.SavePortableSnapshot(executable);
            Assert.True(saved.Saved, saved.SafeMessage);
            Assert.Equal("report-01.json", saved.SnapshotFileName);
            var folder = Path.Combine(directory.FullName, DevShareReportFile.PortableFolderName);
            var path = Assert.Single(Directory.GetFiles(folder));
            Assert.Equal(Encoding.UTF8.GetBytes(report.ToJson()), File.ReadAllBytes(path));
            Assert.DoesNotContain(directory.FullName, prepared.PreviewText);
            Assert.DoesNotContain(directory.FullName, saved.SafeMessage);
            Assert.All(new[] { "processName", "path", "sessionId", "exception", "rawEvents", "samples", "networkEndpoint" },
                field => Assert.DoesNotContain("\"" + field + "\"", prepared.PreviewText, StringComparison.OrdinalIgnoreCase));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void All_eighteen_fixed_counter_categories_keep_units_partial_latency_and_utility_above_100()
    {
        var all = Enum.GetValues<MonitoringMetric>().Select(m => Cpu() with { Metric = m }).ToArray();
        Assert.Equal(18, all.Length);
        all[(int)MonitoringMetric.DiskAverageReadLatencyMilliseconds] = Cpu() with
        { Metric = MonitoringMetric.DiskAverageReadLatencyMilliseconds, Minimum = 0.1, Average = 15.25, Maximum = 201.5 };
        all[(int)MonitoringMetric.DiskAverageWriteLatencyMilliseconds] = Gpu() with
        { Metric = MonitoringMetric.DiskAverageWriteLatencyMilliseconds, Availability = MonitoringAvailability.Unknown,
            UnavailableSamples = 0, UnknownSamples = 18 };
        all[(int)MonitoringMetric.CpuUtilityPercentOfNominalCapacity] = Cpu() with
        { Metric = MonitoringMetric.CpuUtilityPercentOfNominalCapacity, Minimum = 110, Average = 125, Maximum = 155 };
        all[(int)MonitoringMetric.MemoryPagesInputPerSecond] = Cpu() with
        { Metric = MonitoringMetric.MemoryPagesInputPerSecond, Minimum = 0, Average = 1234, Maximum = 5000 };
        all[(int)MonitoringMetric.DiskReadOperationsPerSecond] = Cpu() with
        { Metric = MonitoringMetric.DiskReadOperationsPerSecond, Minimum = 0, Average = 450, Maximum = 3000 };
        all[(int)MonitoringMetric.DiskWriteOperationsPerSecond] = Cpu() with
        { Metric = MonitoringMetric.DiskWriteOperationsPerSecond, Minimum = 0, Average = 25.75, Maximum = 160 };
        var mon = Read(Cancelled(all));
        Assert.False(mon.GetProperty("inputLimitReached").GetBoolean());
        Assert.Equal(18, mon.GetProperty("metrics").GetArrayLength());
        Assert.Equal(18, mon.GetProperty("reportedMetricRows").GetInt32());
        Assert.Equal(0, mon.GetProperty("omittedMetricRows").GetInt32());
        var rows = mon.GetProperty("metrics").EnumerateArray().ToDictionary(r => r.GetProperty("metric").GetString()!);
        Assert.Equal(1234, rows["memoryPagesInputPerSecond"].GetProperty("average").GetDouble());
        Assert.Equal(450, rows["diskReadOperationsPerSecond"].GetProperty("average").GetDouble());
        Assert.Equal(25.75, rows["diskWriteOperationsPerSecond"].GetProperty("average").GetDouble());
        Assert.Equal(15.25, rows["diskAverageReadLatencyMilliseconds"].GetProperty("average").GetDouble());
        Assert.Equal("unknown", rows["diskAverageWriteLatencyMilliseconds"].GetProperty("availability").GetString());
        Assert.Equal(JsonValueKind.Null, rows["diskAverageWriteLatencyMilliseconds"].GetProperty("average").ValueKind);
        Assert.Equal(125, rows["cpuUtilityPercentOfNominalCapacity"].GetProperty("average").GetDouble());
        var wrongBusy = Cpu() with { Minimum = 101, Average = 125, Maximum = 155 };
        Assert.Equal(JsonValueKind.Null, Read(Cancelled(wrongBusy)).GetProperty("metrics")[0].GetProperty("average").ValueKind);
        var wrongUtility = all[(int)MonitoringMetric.CpuUtilityPercentOfNominalCapacity] with { Maximum = 1001 };
        Assert.Equal(JsonValueKind.Null, Read(Cancelled(wrongUtility)).GetProperty("metrics")[0].GetProperty("average").ValueKind);
    }

}
