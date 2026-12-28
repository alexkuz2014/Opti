using System.Text.Json;
using System.Text.RegularExpressions;
using Opti.Analysis;
using Opti.Core.Profile;
using Opti.Workflow.Dev;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class DevShareCompoundMonitoringTests
{
    private static string SessionSource()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Services", "DevShareSession.cs");
            if (File.Exists(path)) return File.ReadAllText(path);
        }
        throw new FileNotFoundException("DEV session source");
    }
    private static string Between(string text, string start, string end)
    {
        int a = text.IndexOf(start, StringComparison.Ordinal), b = text.IndexOf(end, StringComparison.Ordinal);
        Assert.True(a >= 0 && b > a, start);
        return text[a..b];
    }

    [Fact]
    public void Ordinary_and_compound_completion_share_context_reset_but_only_one_publication_each()
    {
        var source = SessionSource();
        var ordinary = Between(source, "public void AnalysisCompleted", "private void AcceptAnalysisContext");
        var context = Between(source, "private void AcceptAnalysisContext", "public void MeasurementCompleted");
        var compound = Between(source, "public void MonitoringCompleted", "private void Publish");
        var publish = Between(source, "private void Publish", "public DevShareReportFolderResult InspectFolder");
        Assert.Contains("AcceptAnalysisContext(result);", ordinary);
        Assert.Single(Regex.Matches(ordinary, @"\bPublish\("));
        Assert.Contains("Publish(DevShareStage.AnalysisCompleted)", ordinary);
        Assert.Contains("_analysis = result;", context);
        Assert.Contains("_collectedAt = result.Profile.CollectedAt.ToUniversalTime();", context);
        foreach (var field in new[] { "_measurements", "_apply", "_rollback", "_demo", "_observation" })
            Assert.Contains(field + " = null;", context);
        Assert.DoesNotContain("Publish(", context);
        Assert.DoesNotContain("SavePortableSnapshot", context);
        Assert.Contains("if (analysis is not null) AcceptAnalysisContext(analysis);", compound);
        Assert.Contains("result.AttemptedSamples <= 0 && analysis is null", compound);
        Assert.Contains("includeContext: analysis is not null", compound);
        Assert.Contains("brain: brain", compound);
        Assert.Contains("brain: brain", publish);
        Assert.DoesNotContain("AnalysisCompleted(", compound);
        Assert.Single(Regex.Matches(compound, @"\bPublish\("));
        Assert.Single(Regex.Matches(publish, @"\bSavePortableSnapshot\("));
        foreach (var field in new[] { "_analysis", "_collectedAt", "_measurements", "_apply", "_rollback", "_demo", "_observation" })
            Assert.Contains("includeContext ? " + field + " : null", publish);
    }

    [Fact]
    public void Fresh_analysis_and_monitoring_fit_one_typed_portable_report_without_an_old_receipt()
    {
        var end = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var observation = new MonitoringResult(MonitoringDuration.Minutes5, end.AddMinutes(-5), end,
            TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5), 60, 60, 0, false,
            [new(MonitoringMetric.CpuPercent, MonitoringAvailability.Available, 60, 0, 0, 0, 0, 20, 40, 100)]);
        var analysisTime = end.AddSeconds(3);
        var accepted = new AnalysisResult { Profile = new SystemProfile { Label = "PRIVATE_SYNTHETIC_MACHINE", CollectedAt = analysisTime }, Findings = [] };
        var report = DevShareReport.Build(accepted, DevShareBuildIdentity.Unknown, analysisTime.AddSeconds(1), analysisTime,
            stage: DevShareStage.MonitoringCompleted, monitoring: observation);
        using var root = JsonDocument.Parse(report.ToJson());
        Assert.Equal("monitoringCompleted", root.RootElement.GetProperty("stage").GetString());
        Assert.Equal(analysisTime, root.RootElement.GetProperty("analysisCollectedAtUtc").GetDateTimeOffset());
        Assert.Equal(end, root.RootElement.GetProperty("monitoring").GetProperty("endedAtUtc").GetDateTimeOffset());
        Assert.Equal(60, root.RootElement.GetProperty("monitoring").GetProperty("attemptedSamples").GetInt32());
        foreach (var field in new[] { "measurements", "actions", "syntheticDemo", "systemObservation" })
            Assert.Equal(JsonValueKind.Null, root.RootElement.GetProperty(field).ValueKind);
        Assert.DoesNotContain("PRIVATE_SYNTHETIC_MACHINE", report.ToJson());
        var prepared = DevShareReportFile.Prepare(report);
        Assert.True(prepared.IsReady);
        Assert.InRange(prepared.ByteCount, 1, DevShareReportFile.MaximumBytes);
        var monitoringOnly = DevShareReport.Build(null, DevShareBuildIdentity.Unknown, analysisTime.AddSeconds(1),
            stage: DevShareStage.MonitoringCompleted, monitoring: observation);
        using var standalone = JsonDocument.Parse(monitoringOnly.ToJson());
        Assert.Equal(JsonValueKind.Null, standalone.RootElement.GetProperty("analysisCollectedAtUtc").ValueKind);
        Assert.Equal(JsonValueKind.Null, standalone.RootElement.GetProperty("hardware").ValueKind);
        Assert.Equal(JsonValueKind.Null, standalone.RootElement.GetProperty("diagnostics").ValueKind);
        Assert.Equal(end, standalone.RootElement.GetProperty("monitoring").GetProperty("endedAtUtc").GetDateTimeOffset());
    }
}
