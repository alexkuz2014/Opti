using System.Collections;
using System.Net;
using System.Text;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;

namespace Opti.Tests;

public sealed class MonitoringHtmlReportTests
{
    private static readonly DateTimeOffset Start = new(2031, 2, 3, 4, 5, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset End = Start.AddMinutes(5);
    private const int Expected = 60;

    private static MonitoringMetricSummary Row(MonitoringMetric metric, int valid = 59, int unavailable = 0, int unknown = 1,
        int failed = 0, double? min = 0, double? average = 10, double? max = 40)
    {
        var state = valid == Expected ? MonitoringAvailability.Available : valid > 0 ? MonitoringAvailability.Partial :
            failed > 0 ? MonitoringAvailability.Failed : unknown > 0 ? MonitoringAvailability.Unknown : MonitoringAvailability.Unavailable;
        return new(metric, state, valid, unavailable, unknown, failed, min, average, max, 100.0 * valid / Expected);
    }
    private static MonitoringResult Complete(IReadOnlyList<MonitoringMetricSummary>? rows = null) => new(
        MonitoringDuration.Minutes5, Start, End, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5), Expected, Expected, 0, false,
        rows ?? Enum.GetValues<MonitoringMetric>().Select(m => m == MonitoringMetric.GpuUtilizationPercent
            ? Row(m, 0, Expected, 0, 0, null, null, null)
            : m == MonitoringMetric.CpuUtilityPercentOfNominalCapacity ? Row(m, min: 110, average: 150, max: 180)
            : Row(m)).ToArray());
    private static ReliabilityResult Events(params ReliabilitySourceSummary[] rows) => new(End, Start, End, rows);
    private static string Plain(string html) => WebUtility.HtmlDecode(html);
    private static string MetricRow(string html, string label)
    {
        html = Plain(html);
        // The passport summary precedes the original detailed table and intentionally repeats
        // some metric labels with different columns. Scope legacy assertions to their table.
        const string caption = "<caption>18 системных показателей</caption>";
        int start = html.IndexOf(caption, StringComparison.Ordinal);
        Assert.True(start >= 0, "detailed metric table missing");
        Assert.Equal(-1, html.IndexOf(caption, start + caption.Length, StringComparison.Ordinal));
        int end = html.IndexOf("</table>", start, StringComparison.Ordinal);
        Assert.True(end > start, "detailed metric table not closed");
        string table = html[start..end];
        string prefix = "<tr><th scope=\"row\">" + label;
        int pos = table.IndexOf(prefix, StringComparison.Ordinal);
        Assert.True(pos >= 0, "fixed detailed row missing");
        Assert.Equal(-1, table.IndexOf(prefix, pos + prefix.Length, StringComparison.Ordinal));
        int rowEnd = table.IndexOf("</tr>", pos, StringComparison.Ordinal);
        Assert.True(rowEnd > pos, "fixed detailed row not closed");
        return table[pos..(rowEnd + 5)];
    }

    [Fact]
    public void CompleteReportIsStaticAccessibleAndTruthfullyShowsAllMetricUnits()
    {
        var input = Complete();
        var html = MonitoringHtmlReport.Build(input);
        var text = Plain(html);
        Assert.Equal(html, MonitoringHtmlReport.Build(input));
        Assert.Contains("<html lang=\"ru\">", html); Assert.Contains("<meta charset=\"utf-8\">", html);
        Assert.Contains("name=\"viewport\"", html); Assert.Contains("Content-Security-Policy", html);
        Assert.Contains("default-src 'none'", html); Assert.Contains("<main>", html); Assert.Contains("<h1>", html);
        Assert.Contains("<caption>18 системных показателей</caption>", text);
        Assert.Contains("scope=\"col\"", html); Assert.Contains("scope=\"row\"", html); Assert.Contains("tabindex=\"0\"", html);
        Assert.Contains("@media (max-width:540px)", html); Assert.Contains("@media print", html); Assert.Contains("@media (forced-colors:active)", html);
        Assert.Contains("<td>150</td>", MetricRow(html, "CPU: полезная работа"));
        Assert.Contains("мс", MetricRow(html, "Средняя задержка чтения"));
        Assert.Contains("страниц/с", MetricRow(html, "Страницы памяти с накопителя"));
        Assert.Contains("Не число ошибок", MetricRow(html, "Страницы памяти с накопителя"));
        Assert.Contains("59 / 60 (98,333 %)", MetricRow(html, "Занятое время CPU"));
        Assert.Contains("<td>0</td>", MetricRow(html, "Занятое время CPU"));
        Assert.Contains("0 / 60 (0 %)", MetricRow(html, "Загрузка GPU"));
        Assert.Contains("Недоступно", MetricRow(html, "Загрузка GPU"));
        Assert.Contains("Сопоставимое измерение до и после изменений не предоставлено", text);
        Assert.Contains("Результат чтения журналов не предоставлен", text);
        Assert.Contains("Подтверждённые пользовательские действия не предоставлены", text);
        foreach (var forbidden in new[] { "<script", "<form", "<iframe", "<img", "href=", "src=", "url(", "http://", "https://", "file:", "javascript:", "C:\\Users" })
            Assert.DoesNotContain(forbidden, html, StringComparison.OrdinalIgnoreCase);
        Assert.InRange(Encoding.UTF8.GetByteCount(html), 1, MonitoringHtmlReport.MaximumUtf8Bytes);
    }

    [Fact]
    public void BadEnumDuplicateInvalidStatisticsAndFalseGpuAreNeverDisplayedAsMeasurements()
    {
        var rows = new[]
        {
            Row((MonitoringMetric)987654321, min: 987654321, average: 987654321, max: 987654321),
            Row(MonitoringMetric.CpuPercent, min: 11, average: 13, max: 17),
            Row(MonitoringMetric.CpuPercent, min: 12, average: 14, max: 18),
            Row(MonitoringMetric.CpuUtilityPercentOfNominalCapacity, min: 1200, average: 1300, max: 1400),
            Row(MonitoringMetric.DpcPercent, min: double.NaN, average: 10, max: 10),
            Row(MonitoringMetric.InterruptPercent, min: -2, average: 3, max: 4),
            Row(MonitoringMetric.MemoryUsedPercent, min: 1, average: 200, max: 100),
            Row(MonitoringMetric.MemoryAvailableMiB, min: 12345678912345670, average: 12345678912345672, max: 12345678912345674),
            Row(MonitoringMetric.CommitUsedPercent) with { CoveragePercent = 100 },
            Row(MonitoringMetric.DiskReadBytesPerSecond) with { Availability = (MonitoringAvailability)999 },
            Row(MonitoringMetric.DiskWriteBytesPerSecond, valid: 1, unknown: 59, min: 2, average: 3, max: 4),
            Row(MonitoringMetric.GpuUtilizationPercent, min: 33, average: 77, max: 88),
            Row(MonitoringMetric.NetworkReceivedBytesPerSecond, min: 0.00005, average: 0.00005, max: 0.00005),
            Row(MonitoringMetric.NetworkSentBytesPerSecond, valid: 0, unavailable: 0, unknown: Expected, min: null, average: null, max: null)
        };
        var html = MonitoringHtmlReport.Build(Complete(rows)); var text = Plain(html);
        foreach (var label in new[] { "Занятое время CPU", "CPU: полезная работа", "Отложенные вызовы DPC", "Аппаратные прерывания", "Занято физической памяти", "Доступно памяти", "Использование commit", "Чтение с дисков", "Запись на диски", "Загрузка GPU" })
            Assert.Contains("Нет корректной строки", MetricRow(html, label));
        Assert.DoesNotContain("987654321", text); Assert.DoesNotContain("NaN", text); Assert.DoesNotContain("Infinity", text);
        Assert.Contains("5E-5", MetricRow(html, "Получено по интерфейсам"));
        Assert.DoesNotContain("Нет корректной строки", MetricRow(html, "Отправлено по интерфейсам"));
        Assert.Contains("Не подтверждено", MetricRow(html, "Отправлено по интерфейсам"));
    }

    [Fact]
    public void InvalidLedgerAndTruncatedCoverageFailClosedWhileCancelledSessionStaysTruthful()
    {
        var bad = Complete() with { ExpectedSamples = 59 };
        var text = Plain(MonitoringHtmlReport.Build(bad));
        Assert.Contains("План, интервалы или счётчики попыток не подтверждены", text);
        Assert.DoesNotContain("59 / 60", text);
        var implausible = Complete() with { Elapsed = TimeSpan.FromSeconds(1) };
        Assert.Contains("План, интервалы или счётчики попыток не подтверждены", Plain(MonitoringHtmlReport.Build(implausible)));
        var stopped = Complete([Row(MonitoringMetric.CpuPercent, valid: 1, unknown: 1, min: 0, average: 0, max: 0)]) with
        { Cancelled = true, AttemptedSamples = 2, SkippedSamples = 1, Elapsed = TimeSpan.FromSeconds(12) };
        var html = MonitoringHtmlReport.Build(stopped); var cancelled = Plain(html);
        Assert.Contains("Наблюдение остановлено", cancelled); Assert.Contains("Ещё не начатые интервалы</dt><dd>57", cancelled);
        Assert.Contains("1 / 60 (1,667 %)", MetricRow(html, "Занятое время CPU"));
        Assert.Contains("Нет корректной строки", MetricRow(html, "Доступно памяти"));
    }

    [Fact]
    public void HistoricalAndDuringCountsAreDistinctAndIncompleteSourceIsNotTotal()
    {
        var reliability = Events(
            new(ReliabilitySource.Hardware, ReliabilityQueryState.CompleteRetained, [new(17, 7, 3, 1, End.AddSeconds(-10))]),
            new(ReliabilitySource.Disk, ReliabilityQueryState.PartialLimit, [new(153, 5, 2, 0, End.AddHours(-2))]),
            new(ReliabilitySource.Display, ReliabilityQueryState.CompleteRetained, []),
            new(ReliabilitySource.AppCrash, ReliabilityQueryState.AccessDenied, []));
        var text = Plain(MonitoringHtmlReport.Build(Complete(), reliability));
        Assert.Contains("<th scope=\"col\">7 суток</th><th scope=\"col\">24 часа</th><th scope=\"col\">Во время наблюдения</th>", text);
        Assert.Contains("<th scope=\"row\">Аппаратные события WHEA</th><td>17</td><td>7</td><td>3</td><td>1</td>", text);
        Assert.Contains("<th scope=\"row\">Диск</th><td>153</td><td>5</td><td>2</td><td>0</td>", text);
        Assert.Contains("Частично: достигнут лимит", text); Assert.Contains("Нет подходящих записей", text); Assert.Contains("Нет доступа", text);
        Assert.Contains("пересекаются; складывать их нельзя", text); Assert.Contains("не число уникальных инцидентов", text);
    }

    [Fact]
    public void ReliabilityRejectsWrongWindowUnknownIdAndDuplicateSourceWithoutShowingCounts()
    {
        var wrongWindow = Events(new ReliabilitySourceSummary(ReliabilitySource.Hardware, ReliabilityQueryState.CompleteRetained,
            [new(17, 127, 22, 1, End)])) with { MonitoringStartedUtc = Start.AddSeconds(-1) };
        var text = Plain(MonitoringHtmlReport.Build(Complete(), wrongWindow));
        Assert.Contains("Время выборки не совпадает", text); Assert.DoesNotContain("<td>127</td>", text);
        var bad = Events(
            new((ReliabilitySource)999, ReliabilityQueryState.CompleteRetained, [new(777777, 99, 99, 99, End)]),
            new(ReliabilitySource.Hardware, ReliabilityQueryState.CompleteRetained, [new(777777, 88, 88, 88, End)]),
            new(ReliabilitySource.Disk, ReliabilityQueryState.CompleteRetained, [new(153, 77, 77, 77, End)]),
            new(ReliabilitySource.Disk, ReliabilityQueryState.CompleteRetained, [new(7, 66, 66, 66, End)]),
            new(ReliabilitySource.AppCrash, (ReliabilityQueryState)999, [new(1000, 55, 55, 55, End)]),
            new(ReliabilitySource.AppHang, ReliabilityQueryState.CompleteRetained, [new(1002, 44, 44, 0, End)]),
            new(ReliabilitySource.Display, ReliabilityQueryState.CompleteRetained, [new(4101, 130, 130, 130, End)]),
            new(ReliabilitySource.FileSystem, ReliabilityQueryState.CompleteRetained, [new(55, 80, 80, 80, End), new(98, 80, 80, 80, End)]));
        text = Plain(MonitoringHtmlReport.Build(Complete(), bad));
        foreach (var value in new[] { "777777", "<td>77</td>", "<td>66</td>", "<td>55</td>", "<td>44</td>", "<td>130</td>", "<td>80</td>" })
            Assert.DoesNotContain(value, text);
        Assert.Contains("Нет корректной выборки", text);
    }

    [Fact]
    public void DnsClientMetadataUsesExactBoundedRowsAndNoPrivatePayload()
    {
        var row=new ReliabilitySourceSummary(ReliabilitySource.DnsClient,ReliabilityQueryState.PartialLimit,[new(1014,4,3,2,End)]);
        var html=Plain(MonitoringHtmlReport.Build(Complete(),Events(row)));
        // Existing HTML table formats all integral values in ru-RU (grouped event code included).
        // The fixed source label and typed DEV code preserve the exact 1014 identifier.
        string formattedId=1014.ToString("N0",System.Globalization.CultureInfo.GetCultureInfo("ru-RU"));
        string exactRow=$"DNS Client (код 1014)</th><td>{formattedId}</td><td>4</td><td>3</td><td>2</td>";
        Assert.Contains(exactRow,html);
        Assert.DoesNotContain("Microsoft-Windows-DNS-Client",html);
        Assert.DoesNotContain("domainName",html,StringComparison.OrdinalIgnoreCase);
        var denied=Plain(MonitoringHtmlReport.Build(Complete(),Events(row with {State=ReliabilityQueryState.AccessDenied})));
        Assert.DoesNotContain(exactRow,denied);
        Assert.Contains("DNS Client (код 1014)</th>",denied);
    }

    [Fact]
    public void ReviewCountsNeverInventBeforeAfterAndInconsistentActionReceiptIsOmitted()
    {
        var good = Plain(MonitoringHtmlReport.Build(Complete(), findings: new(2, 3, 4, 5), reviewedActions: new(3, 1, 1, 1, 1)));
        Assert.Contains("Важные замечания</dt><dd>3", good); Assert.Contains("Предложенные изменения</dt><dd>5", good);
        Assert.Contains("Подтверждённые записи изменений</dt><dd>1", good);
        Assert.Contains("Из применённых отменено</dt><dd>1", good);
        Assert.Contains("Сопоставимое измерение до и после изменений не предоставлено", good);
        var bad = Plain(MonitoringHtmlReport.Build(Complete(), findings: new(-1, int.MaxValue, 4, 5), reviewedActions: new(7, 4, 1, 1, 6)));
        Assert.DoesNotContain("<h3>Сводка проверки конфигурации</h3>", bad);
        Assert.DoesNotContain("<h3>Подтверждённые действия</h3>", bad);
        Assert.Contains("Подтверждённые пользовательские действия не предоставлены", bad);
    }

    private sealed class BoundedList<T>(T[] data) : IReadOnlyList<T>
    {
        public T this[int index] => data[index];
        public int Count => data.Length;
        public IEnumerator<T> GetEnumerator() => throw new InvalidOperationException("renderer must use the bounded index contract");
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void KnownSourceAndMetricListsAreReadWithBoundedIndexesNotArbitraryEnumerators()
    {
        var result = Complete(new BoundedList<MonitoringMetricSummary>(Complete().Metrics.ToArray()));
        var eventRow = new ReliabilitySourceSummary(ReliabilitySource.Hardware, ReliabilityQueryState.CompleteRetained,
            new BoundedList<ReliabilityEventCount>([new(17, 1, 1, 1, End)]));
        var reliability = new ReliabilityResult(End, Start, End, new BoundedList<ReliabilitySourceSummary>([eventRow]));
        var html = Plain(MonitoringHtmlReport.Build(result, reliability));
        Assert.Contains("<th scope=\"row\">Аппаратные события WHEA</th><td>17</td><td>1</td><td>1</td><td>1</td>", html);
        Assert.Contains("59 / 60", html);
    }

    [Fact]
    public void MaximalKnownRowsAndOversizedInputRemainLimited()
    {
        var all = Enum.GetValues<ReliabilitySource>().Select(source => new ReliabilitySourceSummary(source,
            ReliabilityQueryState.PartialLimit, Enumerable.Range(1, 6008).Where(id => WindowsReliabilityEvidence.IsAllowed(source, id))
                .Select(id => new ReliabilityEventCount(id, 20, 10, 5, End)).ToArray())).ToArray();
        var full = MonitoringHtmlReport.Build(Complete(), Events(all), new(10000, 10000, 10000, 10000), new(10000, 10000, 0, 0, 10000));
        Assert.InRange(Encoding.UTF8.GetByteCount(full), 1, MonitoringHtmlReport.MaximumUtf8Bytes);
        var large = MonitoringHtmlReport.Build(Complete(Enumerable.Repeat(Row(MonitoringMetric.CpuPercent), 100).ToArray()),
            Events(Enumerable.Repeat(all[0], 100).ToArray()));
        Assert.InRange(Encoding.UTF8.GetByteCount(large), 1, MonitoringHtmlReport.MaximumUtf8Bytes);
        Assert.Contains("Нет корректной строки", MetricRow(large, "Занятое время CPU"));
        Assert.Contains("Нет корректной выборки", Plain(large));
    }
}
