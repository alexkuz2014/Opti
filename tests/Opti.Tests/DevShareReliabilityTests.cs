using System.Text;
using System.Text.Json;
using Opti.Workflow.Dev;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

/// <summary>Retained event count fixtures only. Does not read an Event Log, service, record or actual computer.</summary>
public sealed class DevShareReliabilityTests
{
    private static readonly DateTimeOffset End = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Start = End.AddMinutes(-5);
    private static readonly DateTimeOffset Created = End.AddSeconds(3);
    private static MonitoringResult Monitor() => new(MonitoringDuration.Minutes5, Start, End, TimeSpan.FromMinutes(5),
        TimeSpan.FromSeconds(5), 60, 60, 0, false, []);
    private static ReliabilityResult Receipt(params ReliabilitySourceSummary[] rows) => new(End, Start, End, rows);
    private static DevShareReport Report(ReliabilityResult? receipt, MonitoringResult? monitoring,
        DevShareSections sections = DevShareSections.All) => DevShareReport.Build(null, DevShareBuildIdentity.Unknown,
            Created, sections: sections, stage: DevShareStage.MonitoringCompleted, monitoring: monitoring, reliability: receipt);
    private static JsonElement Read(ReliabilityResult result, MonitoringResult? monitoring = null)
    {
        using var doc = JsonDocument.Parse(Report(result, monitoring ?? Monitor()).ToJson());
        return doc.RootElement.GetProperty("reliabilityEvidence").Clone();
    }
    private static ReliabilitySourceSummary Hardware(params ReliabilityEventCount[] events) =>
        new(ReliabilitySource.Hardware, ReliabilityQueryState.CompleteRetained, events);
    private static ReliabilityEventCount Hardware17() => new(17, 4, 2, 1, End.AddSeconds(-10));

    [Fact]
    public void Matched_receipt_distinguishes_retained_records_nested_windows_and_query_limits()
    {
        var receipt = Receipt(Hardware(Hardware17()),
            new(ReliabilitySource.Disk, ReliabilityQueryState.PartialLimit, [new(153, 1, 0, 0, End.AddDays(-4))]),
            new(ReliabilitySource.KernelPower, ReliabilityQueryState.AccessDenied, []));
        var report = Report(receipt, Monitor());
        using var doc = JsonDocument.Parse(report.ToJson());
        var root = doc.RootElement;
        Assert.Equal("windowsPassiveSystemCounters", root.GetProperty("monitoring").GetProperty("source").GetString());
        var evidence = root.GetProperty("reliabilityEvidence");
        Assert.Equal("windowsRetainedEventLogMetadata", evidence.GetProperty("source").GetString());
        Assert.True(evidence.GetProperty("contextMatched").GetBoolean());
        Assert.True(evidence.GetProperty("windowValid").GetBoolean());
        Assert.Equal(End, evidence.GetProperty("readThroughUtc").GetDateTimeOffset());
        Assert.Equal(Start, evidence.GetProperty("monitoringStartedUtc").GetDateTimeOffset());
        Assert.True(evidence.GetProperty("retainedRecordsOnly").GetBoolean());
        Assert.False(evidence.GetProperty("uniqueIncidents").GetBoolean());
        Assert.False(evidence.GetProperty("causeEstablished").GetBoolean());
        Assert.Equal(128, evidence.GetProperty("maximumRecordsPerSource").GetInt32());
        var rows = evidence.GetProperty("sources");
        var hardware = rows[0];
        Assert.Equal("hardware", hardware.GetProperty("source").GetString());
        Assert.Equal("completeRetained", hardware.GetProperty("state").GetString());
        var ev = hardware.GetProperty("events")[0];
        Assert.Equal(17, ev.GetProperty("eventId").GetInt32());
        Assert.Equal(4, ev.GetProperty("count7d").GetInt32());
        Assert.Equal(2, ev.GetProperty("count24h").GetInt32());
        Assert.Equal(1, ev.GetProperty("countDuring").GetInt32());
        Assert.Equal(End.AddSeconds(-10), ev.GetProperty("latestUtc").GetDateTimeOffset());
        Assert.Equal("partialLimit", rows[1].GetProperty("state").GetString());
        Assert.Equal(0, rows[1].GetProperty("events")[0].GetProperty("countDuring").GetInt32());
        Assert.Equal("accessDenied", rows[2].GetProperty("state").GetString());
        Assert.Equal(0, rows[2].GetProperty("events").GetArrayLength());
        Assert.InRange(Encoding.UTF8.GetByteCount(report.ToJson()), 1, DevShareReport.MaximumUtf8Bytes);
        foreach (var name in new[] { "machineName", "userId", "providerName", "eventData", "message", "processName", "path", "recordId", "channel" })
            Assert.DoesNotContain("\"" + name + "\"", report.ToJson(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Microsoft-Windows-WHEA-Logger", report.ToJson());
    }

    [Fact]
    public void Stale_or_standalone_receipt_cannot_be_attached_as_evidence_for_a_monitor()
    {
        var receipt = Receipt(Hardware(Hardware17()));
        var wrongWindow = Read(receipt with { MonitoringStartedUtc = Start.AddMinutes(-1) });
        Assert.False(wrongWindow.GetProperty("contextMatched").GetBoolean());
        Assert.False(wrongWindow.GetProperty("windowValid").GetBoolean());
        Assert.Equal(JsonValueKind.Null, wrongWindow.GetProperty("sources").ValueKind);
        Assert.Equal(JsonValueKind.Null, wrongWindow.GetProperty("readThroughUtc").ValueKind);
        using var standalone = JsonDocument.Parse(Report(receipt, null).ToJson());
        Assert.False(standalone.RootElement.TryGetProperty("reliabilityEvidence", out _));
        using var excluded = JsonDocument.Parse(Report(receipt, Monitor(), DevShareSections.Monitoring).ToJson());
        Assert.False(excluded.RootElement.TryGetProperty("reliabilityEvidence", out _));
    }

    [Fact]
    public void Unrecognized_duplicate_inconsistent_or_out_of_window_ids_never_preserve_a_complete_claim()
    {
        var source = Hardware(Hardware17(), new(4101, 9, 9, 9, End), // wrong source for a real allowlisted display ID
            new(99999, 1, 1, 1, End), new(18, 2, 1, 2, End), new(20, 1, 0, 0, End.AddDays(-8)));
        var evidence = Read(Receipt(source));
        var row = evidence.GetProperty("sources")[0];
        Assert.Equal(JsonValueKind.Null, row.GetProperty("state").ValueKind);
        Assert.Equal(5, row.GetProperty("reportedEventRows").GetInt32());
        Assert.Equal(4, row.GetProperty("omittedEventRows").GetInt32());
        Assert.Equal(17, Assert.Single(row.GetProperty("events").EnumerateArray()).GetProperty("eventId").GetInt32());
        Assert.DoesNotContain("99999", evidence.GetRawText());
        Assert.DoesNotContain("4101", evidence.GetRawText());
        var duplicate = Read(Receipt(Hardware(Hardware17(), Hardware17()))).GetProperty("sources")[0];
        Assert.Equal(JsonValueKind.Null, duplicate.GetProperty("state").ValueKind);
        Assert.Equal(0, duplicate.GetProperty("events").GetArrayLength());
        var excess = Read(Receipt(Hardware(new(17, 100, 100, 100, End), new(18, 100, 100, 100, End))))
            .GetProperty("sources")[0];
        Assert.True(excess.GetProperty("inputLimitReached").GetBoolean());
        Assert.Equal(JsonValueKind.Null, excess.GetProperty("events").ValueKind);
        Assert.Equal(JsonValueKind.Null, excess.GetProperty("state").ValueKind);
    }

    [Fact]
    public void Source_rows_are_bounded_and_unknown_or_duplicate_sources_are_omitted()
    {
        var repeated = Hardware(Hardware17());
        var receipt = Read(Receipt(repeated, repeated,
            new((ReliabilitySource)999, ReliabilityQueryState.CompleteRetained, []),
            new(ReliabilitySource.AppCrash, ReliabilityQueryState.BudgetExceeded, [])));
        Assert.Equal(3, receipt.GetProperty("omittedSourceRows").GetInt32());
        var one = Assert.Single(receipt.GetProperty("sources").EnumerateArray());
        Assert.Equal("appCrash", one.GetProperty("source").GetString());
        Assert.Equal("budgetExceeded", one.GetProperty("state").GetString());
        var over = Read(Receipt(Enumerable.Repeat(repeated, WindowsReliabilityEvidence.MaximumSourceRows + 1).ToArray()));
        Assert.True(over.GetProperty("inputLimitReached").GetBoolean());
        Assert.Equal(JsonValueKind.Null, over.GetProperty("sources").ValueKind);
    }

    [Fact]
    public void DnsClientMetadataAddsOnlyExactIdCountsAndNoPayload()
    {
        var receipt=Receipt(Enum.GetValues<ReliabilitySource>().Select(s=>new ReliabilitySourceSummary(s,ReliabilityQueryState.CompleteRetained,
            s==ReliabilitySource.DnsClient?[new(1014,3,2,2,End)]:[])).ToArray());
        var report=Report(receipt,Monitor());
        var raw=report.ToJson();
        var evidence=Read(receipt);Assert.False(evidence.GetProperty("inputLimitReached").GetBoolean());
        var dns=Assert.Single(evidence.GetProperty("sources").EnumerateArray().Where(r=>r.GetProperty("source").GetString()=="dnsClient"));
        Assert.Equal(1014,dns.GetProperty("events")[0].GetProperty("eventId").GetInt32());
        Assert.Equal(2,dns.GetProperty("events")[0].GetProperty("countDuring").GetInt32());
        Assert.DoesNotContain("Microsoft-Windows-DNS-Client",raw);
        foreach(var name in new[]{"eventData","domainName","hostName","serverAddress","message","processName","providerName","recordId"})
            Assert.DoesNotContain("\""+name+"\"",raw,StringComparison.OrdinalIgnoreCase);
        var denied=Read(Receipt(new ReliabilitySourceSummary(ReliabilitySource.DnsClient,ReliabilityQueryState.AccessDenied,[new(1014,2,2,2,End)])));
        Assert.Equal(JsonValueKind.Null,denied.GetProperty("sources")[0].GetProperty("events").ValueKind);
    }

    [Fact]
    public void Invalid_wall_clock_can_report_unavailability_but_not_counts_or_complete_history()
    {
        var monitor = Monitor() with { StartedUtc = End, EndedUtc = Start };
        var receipt = new ReliabilityResult(Start, End, Start, [new(ReliabilitySource.Display, ReliabilityQueryState.Unavailable, []),
            Hardware(Hardware17())]);
        var projection = Read(receipt, monitor);
        Assert.True(projection.GetProperty("contextMatched").GetBoolean());
        Assert.False(projection.GetProperty("windowValid").GetBoolean());
        Assert.Equal(JsonValueKind.Null, projection.GetProperty("monitoringStartedUtc").ValueKind);
        Assert.Equal(JsonValueKind.Null, projection.GetProperty("readThroughUtc").ValueKind);
        var rows = projection.GetProperty("sources");
        Assert.Equal(JsonValueKind.Null, rows[0].GetProperty("events").ValueKind);
        Assert.Equal(JsonValueKind.Null, rows[0].GetProperty("state").ValueKind);
        Assert.Equal("unavailable", rows[1].GetProperty("state").GetString());
        Assert.Equal(0, rows[1].GetProperty("events").GetArrayLength());
    }
}
