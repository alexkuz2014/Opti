using System.Net;
using System.Text;
using System.Text.Json;
using Opti.Analysis;
using Opti.Core.Profile;
using Opti.Workflow.Dev;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;

namespace Opti.Tests;

/// <summary>Invented anonymous aggregates from fixed groups. No process enumeration, browser or native call.</summary>
public sealed class BrowserMemoryReportTests
{
    private static readonly DateTimeOffset End = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Capture = End.AddSeconds(3);
    private const long MiB = 1048576;
    private const string Secret = "PRIVATE_SYNTHETIC_OLD_PROCESS_NAME_OR_PATH";
    private static BrowserMemoryGroup Chrome() => new(BrowserMemoryKind.Chrome, 5, 4, 3,
        new(2, 2 * MiB), new(3, 8 * MiB), new(3, 10 * MiB));
    private static BrowserMemoryGroup Firefox() => new(BrowserMemoryKind.Firefox, 2, 2, 2,
        new(0, null), new(2, 0), new(2, 4 * MiB));
    private static ProcessMemorySnapshot Snapshot(params BrowserMemoryGroup[] groups) => new(Capture, 999, true, true, true, false,
        12, 10, 8, 5, 6, 7, groups, [7*MiB, 4*MiB, 2*MiB, MiB, 0], [15*MiB, 5*MiB, 3*MiB, 0, 0]);
    private static MonitoringResult Monitor() => new(MonitoringDuration.Minutes5, End.AddMinutes(-5), End, TimeSpan.FromMinutes(5),
        TimeSpan.FromSeconds(5), 60, 60, 0, false, Enum.GetValues<MonitoringMetric>().Select(m =>
            m == MonitoringMetric.GpuUtilizationPercent ? new MonitoringMetricSummary(m, MonitoringAvailability.Unavailable, 0, 60, 0, 0, null, null, null, 0)
                : new MonitoringMetricSummary(m, MonitoringAvailability.Available, 60, 0, 0, 0, 0, 20, 40, 100)).ToArray());
    private static DevShareReport Dev(ProcessMemorySnapshot? snapshot, DevShareSections sections = DevShareSections.All) =>
        DevShareReport.Build(new AnalysisResult { Profile = new SystemProfile { Label = Secret, CollectedAt = Capture,
            Memory = new() { ProcessMemory = snapshot, TopConsumers = [new ProcessUsage { Name = Secret, Pid = 987654321, WorkingSetMb = 1000 }] } },
            Findings = [] }, DevShareBuildIdentity.Unknown, Capture.AddSeconds(1), Capture, sections, stage: DevShareStage.AnalysisCompleted);
    private static JsonElement Json(ProcessMemorySnapshot snapshot)
    {
        using var root = JsonDocument.Parse(Dev(snapshot).ToJson());
        return root.RootElement.GetProperty("browserMemory").Clone();
    }

    [Fact]
    public void Startup_legacy_and_explicit_exclusion_do_not_add_browser_memory_keys()
    {
        using var startup = JsonDocument.Parse(DevShareReport.Build(null, DevShareBuildIdentity.Unknown, Capture,
            stage: DevShareStage.Startup).ToJson());
        Assert.Equal("all", startup.RootElement.GetProperty("includedSections").GetString());
        Assert.False(startup.RootElement.TryGetProperty("browserMemory", out _));
        using var legacy = JsonDocument.Parse(Dev(null).ToJson());
        Assert.False(legacy.RootElement.TryGetProperty("browserMemory", out _));
        Assert.DoesNotContain(Secret, legacy.RootElement.GetRawText());
        using var excluded = JsonDocument.Parse(Dev(Snapshot(Chrome()), DevShareSections.Hardware).ToJson());
        Assert.False(excluded.RootElement.TryGetProperty("browserMemory", out _));
        Assert.DoesNotContain("browser-memory-title", MonitoringHtmlReport.Build(Monitor()));
    }

    [Fact]
    public void Valid_browser_groups_keep_partial_coverage_and_never_substitute_commit_or_shared_total_for_resident()
    {
        var snapshot = Snapshot(Firefox(), Chrome());
        Assert.True(snapshot.IsValid);
        var report = Dev(snapshot).ToJson();
        Assert.DoesNotContain(Secret, report);
        Assert.DoesNotContain("987654321", report);
        foreach (var field in new[] { "pid", "name", "path", "commandLine", "tabs", "extensions", "topConsumers" })
            Assert.DoesNotContain("\"" + field + "\"", report, StringComparison.OrdinalIgnoreCase);
        var summary = Json(snapshot);
        Assert.True(summary.GetProperty("inputValid").GetBoolean());
        Assert.Equal("windowsProcessMemorySnapshot", summary.GetProperty("source").GetString());
        Assert.Equal("exactBasenameAllowlist", summary.GetProperty("classification").GetString());
        Assert.Equal(Capture, summary.GetProperty("capturedAtUtc").GetDateTimeOffset());
        Assert.Equal(12, summary.GetProperty("enumeratedProcesses").GetInt32());
        Assert.Equal(2, summary.GetProperty("unattemptedProcesses").GetInt32());
        Assert.Equal(2, summary.GetProperty("failedProcesses").GetInt32());
        Assert.Equal(5, summary.GetProperty("privateResidentCovered").GetInt32());
        Assert.Equal(6, summary.GetProperty("privateCommitCovered").GetInt32());
        Assert.Equal(7, summary.GetProperty("workingSetCovered").GetInt32());
        Assert.True(summary.GetProperty("budgetReached").GetBoolean());
        Assert.True(summary.GetProperty("sharedInclusiveWorkingSetMayDoubleCount").GetBoolean());
        Assert.True(summary.GetProperty("largestListsAreIndependent").GetBoolean());
        Assert.Equal(new long[] { 7*MiB, 4*MiB, 2*MiB, MiB, 0 }, summary.GetProperty("largestPrivateResidentBytes").EnumerateArray().Select(e => e.GetInt64()).ToArray());
        Assert.Equal(new long[] { 15*MiB, 5*MiB, 3*MiB, 0, 0 }, summary.GetProperty("largestPrivateCommitBytes").EnumerateArray().Select(e => e.GetInt64()).ToArray());
        Assert.False(summary.GetProperty("causeEstablished").GetBoolean());
        var groups = summary.GetProperty("browsers");
        var chrome = groups[0]; var firefox = groups[1];
        Assert.Equal("chrome", chrome.GetProperty("kind").GetString());
        Assert.Equal(5, chrome.GetProperty("enumeratedProcesses").GetInt32());
        Assert.Equal(1, chrome.GetProperty("failedProcesses").GetInt32());
        Assert.Equal(2, chrome.GetProperty("privateResident").GetProperty("coveredProcesses").GetInt32());
        Assert.Equal(3, chrome.GetProperty("privateResident").GetProperty("uncoveredEnumeratedProcesses").GetInt32());
        Assert.Equal(2 * MiB, chrome.GetProperty("privateResident").GetProperty("sumBytes").GetInt64());
        Assert.Equal(8 * MiB, chrome.GetProperty("privateCommit").GetProperty("sumBytes").GetInt64());
        Assert.Equal(10 * MiB, chrome.GetProperty("sharedInclusiveWorkingSet").GetProperty("sumBytes").GetInt64());
        Assert.Equal("firefox", firefox.GetProperty("kind").GetString());
        Assert.Equal(JsonValueKind.Null, firefox.GetProperty("privateResident").GetProperty("sumBytes").ValueKind);
        Assert.Equal(0, firefox.GetProperty("privateCommit").GetProperty("sumBytes").GetInt64());
        Assert.Equal(4 * MiB, firefox.GetProperty("sharedInclusiveWorkingSet").GetProperty("sumBytes").GetInt64());
        var html = WebUtility.HtmlDecode(MonitoringHtmlReport.Build(Monitor(), browserMemory: snapshot));
        Assert.Contains("Срез памяти браузеров", html);
        Assert.Contains("отдельный моментальный локальный срез", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Частная резидентная, МиБ", html);
        Assert.Contains("Частный commit, МиБ", html);
        Assert.Contains("Рабочий набор с общими страницами, МиБ", html);
        Assert.Contains("2 / 5 процессов", html);
        Assert.Contains("0 / 2 процессов", html);
        Assert.Contains("Firefox", html);
        Assert.Contains("Chrome", html);
        Assert.Contains("общий PID — одна группа", html);
        Assert.Contains("Это оценка Chrome, не независимые суммы ОЗУ", html);
        Assert.Contains("Всегда оставлять эти сайты активными", html);
        Assert.Contains("Не завершайте процессы", html);
        Assert.Contains("Данные о вкладках и расширениях в Opti не собраны", html);
        // Preserve the existing standalone, offline HTML contract; official guidance links remain in the local finding.
        foreach (var token in new[] { "href=", "src=", "http://", "https://", "<script" })
            Assert.DoesNotContain(token, html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Shift+Esc", report);
        Assert.Contains("могут считаться несколько раз", html);
        Assert.Contains("Крупнейшие анонимные значения по всем прочитанным процессам", html);
        Assert.Contains("Позиции двух списков не сопоставляются", html);
        Assert.Contains("7; 4; 2; 1; 0", html);
        Assert.Contains("15; 5; 3; 0; 0", html);
        Assert.DoesNotContain(Secret, html);
        Assert.DoesNotContain("chrome.exe", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Invalid_unknown_duplicate_and_incomplete_counter_ledgers_are_not_guessed_or_partially_exported()
    {
        var invalids = new[] { Snapshot(Chrome(), Chrome()), Snapshot(Chrome() with { Kind = BrowserMemoryKind.Unknown }),
            Snapshot(Chrome() with { Kind = (BrowserMemoryKind)99999 }), Snapshot(Chrome() with { PrivateResident = new(0, 0) }),
            Snapshot(Chrome()) with { PrivateResidentCovered = int.MaxValue }, Snapshot(Chrome()) with { AttemptedProcesses = 11, BudgetReached = false },
            Snapshot(Chrome()) with { LargestPrivateResidentBytes = [7*MiB, 2*MiB, 4*MiB, MiB, 0] },
            Snapshot(Chrome()) with { LargestPrivateCommitBytes = Enumerable.Repeat(987654321L, 6).ToArray() },
            Snapshot(Enumerable.Repeat(Chrome(), 8).ToArray()) };
        foreach (var snapshot in invalids)
        {
            Assert.False(snapshot.IsValid);
            var summary = Json(snapshot);
            Assert.False(summary.GetProperty("inputValid").GetBoolean());
            Assert.Equal(JsonValueKind.Null, summary.GetProperty("browsers").ValueKind);
            Assert.Equal(JsonValueKind.Null, summary.GetProperty("enumeratedProcesses").ValueKind);
            Assert.DoesNotContain("99999", summary.GetRawText());
            var html = WebUtility.HtmlDecode(MonitoringHtmlReport.Build(Monitor(), browserMemory: snapshot));
            Assert.Contains("Корректный агрегированный срез не подтверждён", html);
            Assert.DoesNotContain("<th scope=\"row\">Chrome</th>", html);
            Assert.DoesNotContain("Chrome: Shift+Esc", html);
        }
    }

    [Fact]
    public void Unavailable_and_uncertain_clock_do_not_claim_no_browsers_or_zero_memory()
    {
        Assert.DoesNotContain("Chrome: Shift+Esc", MonitoringHtmlReport.Build(Monitor(), browserMemory: Snapshot(Firefox())));
        var chromeUnknown = new ProcessMemorySnapshot(Capture, 999, true, true, false, false,
            2, 2, 0, 0, 0, 0, [new(BrowserMemoryKind.Chrome, 2, 2, 0, new(0, null), new(0, null), new(0, null))], [], []);
        Assert.True(chromeUnknown.IsValid);
        Assert.DoesNotContain("Chrome: Shift+Esc", MonitoringHtmlReport.Build(Monitor(), browserMemory: chromeUnknown));
        var snapshot = ProcessMemorySnapshot.Unavailable(Capture);
        Assert.True(snapshot.IsValid);
        var summary = Json(snapshot);
        Assert.False(summary.GetProperty("enumerationSucceeded").GetBoolean());
        Assert.Empty(summary.GetProperty("browsers").EnumerateArray());
        var html = WebUtility.HtmlDecode(MonitoringHtmlReport.Build(Monitor(), browserMemory: snapshot));
        Assert.Contains("Пустой результат не означает отсутствие браузеров", html);
        var uncertain = new ProcessMemorySnapshot(Capture, 999, true, true, false, true,
            2, 2, 0, 0, 0, 0, [new(BrowserMemoryKind.Edge, 2, 2, 0, new(0, null), new(0, null), new(0, null))], [], []);
        Assert.True(uncertain.IsValid);
        summary = Json(uncertain);
        Assert.True(summary.GetProperty("clockUncertain").GetBoolean());
        Assert.Equal(JsonValueKind.Null, summary.GetProperty("capturedAtUtc").ValueKind);
        Assert.Equal(JsonValueKind.Null, summary.GetProperty("browsers")[0].GetProperty("privateResident").GetProperty("sumBytes").ValueKind);
    }

    [Fact]
    public void Full_fixed_browser_group_table_keeps_report_bounded_and_file_publication_explicit()
    {
        var groups = Enum.GetValues<BrowserMemoryKind>().Where(k => k != BrowserMemoryKind.Unknown).Select(k =>
            new BrowserMemoryGroup(k, 1, 1, 1, new(1, ProcessMemorySnapshot.MaximumPerProcessBytes),
                new(1, ProcessMemorySnapshot.MaximumPerProcessBytes), new(1, ProcessMemorySnapshot.MaximumPerProcessBytes))).ToArray();
        Assert.Equal(7, groups.Length);
        var largest = Enumerable.Repeat(ProcessMemorySnapshot.MaximumPerProcessBytes, 5).ToArray();
        var snapshot = new ProcessMemorySnapshot(Capture, 2000, true, true, false, false, 7, 7, 7, 7, 7, 7, groups, largest, largest);
        Assert.True(snapshot.IsValid);
        var monitor = Monitor();
        var all = new (ReliabilitySource Source, int[] Ids)[]
        {
            (ReliabilitySource.Hardware, [1,17,18,19,20]), (ReliabilitySource.Disk, [7,11,51,153,157]),
            (ReliabilitySource.StorageController, [129]), (ReliabilitySource.FileSystem, [55,98]), (ReliabilitySource.Display, [4101]),
            (ReliabilitySource.KernelPower, [41]), (ReliabilitySource.UnexpectedShutdown, [6008]), (ReliabilitySource.AppCrash, [1000]),
            (ReliabilitySource.AppHang, [1002]), (ReliabilitySource.WindowsErrorReporting, [1001]), (ReliabilitySource.ResourceExhaustion, [2004]), (ReliabilitySource.DnsClient,[1014]),
        };
        var events = new ReliabilityResult(End, monitor.StartedUtc, End, all.Select(row => new ReliabilitySourceSummary(row.Source,
            ReliabilityQueryState.CompleteRetained, row.Ids.Select(id => new ReliabilityEventCount(id, 1, 1, 1, End)).ToArray())).ToArray());
        var html = MonitoringHtmlReport.Build(monitor, events, new(10000, 10000, 10000, 10000),
            browserMemory: snapshot);
        Assert.InRange(Encoding.UTF8.GetByteCount(html), 1, MonitoringHtmlReport.MaximumUtf8Bytes);
        Assert.InRange(Encoding.UTF8.GetByteCount(Dev(snapshot).ToJson()), 1, DevShareReport.MaximumUtf8Bytes);
        var folder = Directory.CreateTempSubdirectory("opti-browser-memory-html-fixture-");
        try
        {
            Assert.Empty(Directory.GetFileSystemEntries(folder.FullName));
            var path = MonitoringHtmlFile.Save(folder.FullName, monitor, events, new(10000,10000,10000,10000), browserMemory: snapshot);
            Assert.EndsWith(".html", path);
            Assert.Equal(html, File.ReadAllText(path));
            Assert.Equal(path, Assert.Single(Directory.GetFiles(Path.Combine(folder.FullName, "monitoring"))));
        }
        finally { folder.Delete(recursive: true); }
    }
}
