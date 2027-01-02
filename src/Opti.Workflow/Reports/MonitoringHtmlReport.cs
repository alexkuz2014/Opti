using System.Globalization;
using System.Net;
using System.Text;
using Opti.Workflow.Monitoring;
using Opti.Core.Profile;
using Opti.Analysis.Detectors;

namespace Opti.Workflow.Reports;

/// <summary>Optional concise counts from the same actual diagnostic review. No finding text or identity.</summary>
public sealed record MonitoringFindingsCounts(int Advice, int Important, int Critical, int ProposedChanges);
/// <summary>Optional completed, user-reviewed action receipt counts. Applied means confirmed writes; RolledBack is a subset.</summary>
public sealed record MonitoringReviewedActionCounts(int Reviewed, int Applied, int Skipped, int Failed, int RolledBack);

/// <summary>Pure offline rendering of fixed, typed aggregates only. Saving or opening is the caller's separate explicit action.</summary>
public static class MonitoringHtmlReport
{
    // Existing report retains its original bound; each independently bounded passport fragment adds at most 24 KiB.
    private const int MaximumLegacyUtf8Bytes = 64 * 1024, MaximumPassportFragmentUtf8Bytes = 24 * 1024;
    public const int MaximumUtf8Bytes = MaximumLegacyUtf8Bytes + 2 * MaximumPassportFragmentUtf8Bytes +
        TechnicalPassportNamedActionsHtml.MaximumUtf8Bytes;
    private const int MaximumMetrics = 18, MaximumSources = WindowsReliabilityEvidence.MaximumSourceRows, MaximumReviewCount = 10000;
    // Rendering quality/bounds guard, not a purported hardware limit.
    private const double MaximumNumericValue = 1e15;
    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");
    private static readonly (MonitoringMetric Metric, string Label, string Unit, string Detail)[] MetricRows =
    [
        (MonitoringMetric.CpuPercent, "Занятое время CPU", "%", "Доля занятого процессорного времени; не оценка скорости работы."),
        (MonitoringMetric.CpuUtilityPercentOfNominalCapacity, "CPU: полезная работа", "% номинала", "Нормированная нагрузка; при ускорении может превышать 100 %. Не частота в МГц."),
        (MonitoringMetric.DpcPercent, "Отложенные вызовы DPC", "% времени CPU", "Доля процессорного времени, не задержка DPC в миллисекундах."),
        (MonitoringMetric.InterruptPercent, "Аппаратные прерывания", "% времени CPU", "Доля процессорного времени; источник драйвера не определён."),
        (MonitoringMetric.MemoryUsedPercent, "Занято физической памяти", "%", "Физическая память минус доступная, включая доступные страницы standby."),
        (MonitoringMetric.MemoryAvailableMiB, "Доступно памяти", "МиБ", "Доступная физическая память; 1 МиБ = 1 048 576 байт."),
        (MonitoringMetric.CommitUsedPercent, "Использование commit", "%", "Обязательства по памяти относительно системного лимита; не загрузка RAM."),
        (MonitoringMetric.MemoryPagesInputPerSecond, "Страницы памяти с накопителя", "страниц/с", "Страницы, прочитанные для устранения жёстких страничных ошибок. Не число ошибок."),
        (MonitoringMetric.DiskReadBytesPerSecond, "Чтение с дисков", "Б/с", "Суммарная скорость чтения физических дисков; без имён устройств."),
        (MonitoringMetric.DiskWriteBytesPerSecond, "Запись на диски", "Б/с", "Суммарная скорость записи физических дисков."),
        (MonitoringMetric.DiskReadOperationsPerSecond, "Операции чтения", "операций/с", "Частота операций, не размер переданных данных."),
        (MonitoringMetric.DiskWriteOperationsPerSecond, "Операции записи", "операций/с", "Частота операций, не размер переданных данных."),
        (MonitoringMetric.DiskAverageReadLatencyMilliseconds, "Средняя задержка чтения", "мс", "Только при измеренных операциях чтения; не задержка приложения."),
        (MonitoringMetric.DiskAverageWriteLatencyMilliseconds, "Средняя задержка записи", "мс", "Только при измеренных операциях записи; не задержка приложения."),
        (MonitoringMetric.DiskQueueLength, "Средняя очередь дисков", "запросов", "Счётчик средней очереди, не число зависаний."),
        (MonitoringMetric.NetworkReceivedBytesPerSecond, "Получено по интерфейсам", "Б/с", "Сумма трафика активных интерфейсов; виртуальные интерфейсы могут учитывать один и тот же трафик."),
        (MonitoringMetric.NetworkSentBytesPerSecond, "Отправлено по интерфейсам", "Б/с", "Пассивно прочитанные счётчики; не тест скорости интернета, задержки или потерь."),
        (MonitoringMetric.GpuUtilizationPercent, "Загрузка GPU", "%", "Надёжный общий счётчик GPU не поддерживается в этой версии наблюдения.")
    ];
    private static readonly (ReliabilitySource Source, string Label)[] SourceRows =
    [
        (ReliabilitySource.Hardware, "Аппаратные события WHEA"), (ReliabilitySource.Disk, "Диск"),
        (ReliabilitySource.StorageController, "Контроллер накопителя"), (ReliabilitySource.FileSystem, "Файловая система"),
        (ReliabilitySource.Display, "Графика / дисплей"), (ReliabilitySource.KernelPower, "Питание / запуск системы"),
        (ReliabilitySource.UnexpectedShutdown, "Неожиданное завершение"), (ReliabilitySource.ResourceExhaustion, "Исчерпание ресурсов"),
        (ReliabilitySource.AppCrash, "Сбои приложений"), (ReliabilitySource.AppHang, "Зависания приложений"),
        (ReliabilitySource.WindowsErrorReporting, "Отчёты Windows об ошибках"),
        (ReliabilitySource.DnsClient, "DNS Client (код 1014)")
    ];

    public static string Build(MonitoringResult result, ReliabilityResult? reliability = null,
        MonitoringFindingsCounts? findings = null, MonitoringReviewedActionCounts? reviewedActions = null,
        ProcessMemorySnapshot? browserMemory = null, MonitoringPostActionReport? postAction = null, AdaptiveFeedbackReport? adaptive = null, BrainMonitoringReport? brain = null,
        TechnicalPassportInventory? inventory = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        var validated = ValidateSession(result);
        var metrics = validated.LedgerValid ? ValidMetrics(result) : new Dictionary<MonitoringMetric, MonitoringMetricSummary>();
        var html = new StringBuilder(24000);
        // Static markup/CSS; dynamic text goes through Text(). No script/includes or resolving URLs from input.
        html.Append("<!doctype html><html lang=\"ru\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">")
            .Append("<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'\">")
            .Append("<title>Opti — отчёт наблюдения</title><style>").Append(Css).Append("</style></head><body><main>")
            .Append("<header><p class=\"brand\">Opti</p><h1>Отчёт наблюдения за ПК</h1><p class=\"lead\">Локальная диагностика по измеренным системным счётчикам Windows и выбранным событиям. Это не замер FPS, не доказательство причины фризов и не гарантия прироста производительности.</p></header>")
            .Append("<section aria-labelledby=\"summary-title\"><h2 id=\"summary-title\">Кратко</h2>");
        if (brain is not null && brain.Matches(result, reliability))
            html.Append("<p class=\"note\">Ниже — отдельная сводка последнего возвращённого окна, не всей проверки Opti Brain.</p>");
        if (validated.LedgerValid)
        {
            html.Append("<p>"); Text(html, result.Cancelled ? "Наблюдение остановлено. Отчёт содержит только полученную часть данных." : "Наблюдение завершено. Отчёт отражает полученные данные, а не непрерывную трассу.");
            html.Append("</p><dl class=\"summary\">");
            Field(html, "Запрошенная длительность", ((int)result.Duration).ToString(Ru) + " мин");
            Field(html, "Фактическое время", validated.ElapsedValid ? DurationText(result.Elapsed) : "Не подтверждено");
            Field(html, "Интервал", "5 с (плановый)");
            Field(html, "Попытки измерения", Int(result.AttemptedSamples) + " из " + Int(result.ExpectedSamples));
            Field(html, "Пропущенные интервалы", Int(result.SkippedSamples));
            Field(html, "Ещё не начатые интервалы", Int(result.ExpectedSamples - result.AttemptedSamples - result.SkippedSamples));
            Field(html, "Начало (UTC)", validated.UtcValid ? Utc(result.StartedUtc) : "Не подтверждено");
            Field(html, "Окончание (UTC)", validated.UtcValid ? Utc(result.EndedUtc) : "Не подтверждено");
            Field(html, "Показатели с измеренными значениями", Int(metrics.Values.Count(m => m.ValidSamples > 0)) + " из " + Int(MaximumMetrics));
            html.Append("</dl>");
            if (metrics.Count != MaximumMetrics) html.Append("<p class=\"note\">Для части показателей корректная строка сводки отсутствует. Их значения не включены.</p>");
            if (!validated.UtcValid) html.Append("<p class=\"note\">UTC-время не подтверждено; длительность учитывается по монотонным часам отдельно.</p>");
        }
        else html.Append("<p class=\"note\">План, интервалы или счётчики попыток не подтверждены. Числовые показатели и связанные события не выводятся.</p>");
        html.Append("</section><p class=\"note\">Технический паспорт для передачи: используются ограниченные сведения без сырых журналов, имён пользователей, сетевых адресов и путей. Даже состав оборудования может быть узнаваемым; просмотрите отчёт перед передачей.</p>");
        var inventoryHtml = PassportFragment(builder => TechnicalPassportInventoryHtml.Append(builder, inventory),
            "<section><h2>Технический паспорт: конфигурация</h2><p>Сведения недоступны.</p></section>");
        var measurementsHtml = PassportFragment(builder => TechnicalPassportMeasurementsHtml.Append(builder,
            TechnicalPassportMeasurements.Capture(result, reliability, brain)),
            "<section><h2>Технический паспорт: измерения</h2><p>Сведения недоступны.</p></section>");
        int passportBytes = Encoding.UTF8.GetByteCount(inventoryHtml) + Encoding.UTF8.GetByteCount(measurementsHtml);
        html.Append(inventoryHtml).Append(measurementsHtml);
        html.Append("<section aria-labelledby=\"metrics-title\"><h2 id=\"metrics-title\">Системные показатели</h2>")
            .Append("<p>Среднее, минимум и максимум рассчитаны только по действительным наблюдениям. Покрытие — число действительных наблюдений от запланированных; неизвестное значение не равно нулю. Значения не выражают причинную связь между показателями.</p>")
            .Append("<div class=\"table-wrap\" role=\"region\" aria-label=\"Таблица системных показателей, прокрутка\" tabindex=\"0\"><table><caption>18 системных показателей</caption><thead><tr><th scope=\"col\">Показатель</th><th scope=\"col\">Единица</th><th scope=\"col\">Минимум</th><th scope=\"col\">Среднее</th><th scope=\"col\">Максимум</th><th scope=\"col\">Покрытие</th><th scope=\"col\">Состояние и пропуски чтения</th></tr></thead><tbody>");
        foreach (var row in MetricRows)
        {
            html.Append("<tr><th scope=\"row\">"); Text(html, row.Label);
            html.Append("<span class=\"detail\">"); Text(html, row.Detail); html.Append("</span></th>"); Cell(html, row.Unit);
            if (!metrics.TryGetValue(row.Metric, out var metric))
            { Cell(html, "—"); Cell(html, "—"); Cell(html, "—"); Cell(html, "—"); Cell(html, "Нет корректной строки"); }
            else
            {
                Cell(html, Number(metric.Minimum)); Cell(html, Number(metric.Average)); Cell(html, Number(metric.Maximum));
                Cell(html, Int(metric.ValidSamples) + " / " + Int(result.ExpectedSamples) + " (" + Number(metric.CoveragePercent) + " %)");
                html.Append("<td>"); Text(html, AvailabilityLabel(metric.Availability)); html.Append("<span class=\"detail\">");
                Text(html, "Недоступно: " + Int(metric.UnavailableSamples) + "; неизвестно: " + Int(metric.UnknownSamples) + "; ошибки: " + Int(metric.FailedSamples));
                html.Append("</span></td>");
            }
            html.Append("</tr>");
        }
        html.Append("</tbody></table></div><p class=\"note\">Источники: системные счётчики PDH, локальные показатели памяти и пассивные байтовые счётчики сетевых интерфейсов. Нет данных частоты кадров, GPU и индивидуальных процессов. Среднее по выборке не является средней за все пропущенные интервалы или средневзвешенной задержкой каждой операции.</p></section>");
        // A separate fixed aggregate from adjacent accepted passive interface reads.
        if (result.LinkCounters is not null)
        {
            html.Append("<section aria-labelledby=\"link-counter-title\"><h2 id=\"link-counter-title\">LinkBrain: локальные интерфейсы</h2><ul>");
            foreach (var line in LinkCounterEvidence.DetailLines(LinkCounterEvidence.Assess(result)))
            { html.Append("<li>"); Text(html, line); html.Append("</li>"); }
            html.Append("</ul></section>");
        }
        // A separate accepted-slot categorical source, not a reconstruction from post-scan hardware snapshots.
        var decision = PracticalMonitoringResolution.EvaluateSnapshot(result,reliability);
        bool earlierStabilityOrUnknown = brain is not null && brain.Matches(result,reliability) &&
            (brain.RetainedEvents?.Coverage == BrainReliabilityCoverage.Invalid ||
             brain.RetainedEvents?.Earlier?.Any(row => row.Source is ReliabilitySource.Hardware or ReliabilitySource.Disk or
                 ReliabilitySource.StorageController or ReliabilitySource.FileSystem) == true);
        html.Append("<section aria-labelledby=\"power-source-title\"><h2 id=\"power-source-title\">Источник питания в принятых опросах</h2><ul>");
        foreach (var line in PowerSourceEvidence.DetailLines(PowerSourceEvidence.Assess(result),
            !earlierStabilityOrUnknown && decision is not null && !decision.StabilityStop &&
            !decision.NextSteps.Any(s => s.Priority == DiagnosticStepPriority.StabilityFirst)))
        { html.Append("<li>"); Text(html, line); html.Append("</li>"); }
        html.Append("</ul></section>");
        // A separate source receipt from the original runner, never reconstructed from unrelated means.
        html.Append("<section aria-labelledby=\"memory-read-title\"><h2 id=\"memory-read-title\">Совместные опросы памяти и чтения диска</h2><ul>");
        foreach (var line in MemoryReadEvidence.DetailLines(MemoryReadEvidence.Assess(result)))
        { html.Append("<li>"); Text(html, line); html.Append("</li>"); }
        html.Append("</ul>");
        // Historical report: evaluate a strictly bounded snapshot of this completed source window, not today's clock.
        // Reuse the same decision for joint evidence and practical resolutions.
        if (result.MemoryReadSlots is not null && decision is not null)
        {
            if (decision.StabilityStop)
                html.Append("<p class=\"note\">Сначала проверьте стабильность по событиям Windows. Рекомендации ниже не являются планом изменений.</p>");
            foreach (var step in decision.NextSteps.Where(s => s.Evidence.Any(e => e.Source == DiagnosticEvidenceSource.JointPollingReceipt)))
            {
                html.Append("<p><strong>"); Text(html, step.Title); html.Append("</strong>. ");
                Text(html, step.Instruction); html.Append("</p>");
            }
        }
        html.Append("</section>");
        var workloadChoice = brain is not null && brain.Matches(result, reliability) ? brain.WorkloadPracticalCard() : null;
        if (brain is not null && brain.Matches(result, reliability)) AppendBrain(html, brain);
        AppendReliability(html, result, reliability, validated);
        if (browserMemory is not null) AppendBrowserMemory(html, BrowserMemoryReportProjection.Project(browserMemory));
        var namedActionsHtml = TechnicalPassportNamedActionsHtml.Render(postAction);
        passportBytes += Encoding.UTF8.GetByteCount(namedActionsHtml);
        AppendReview(html, findings, reviewedActions, postAction, namedActionsHtml);
        if (adaptive is not null) AdaptiveFeedbackHtml.Append(html, adaptive);
        var persistentPressure = brain?.PersistentPressureFor(result,reliability);
        int practicalStart = html.Length;
        PracticalMonitoringResolution.AppendHtml(html, PracticalMonitoringResolution.FromDecision(decision, includeGenericResourceChoices: workloadChoice is null, persistentPressure: persistentPressure), workloadChoice is not null);
        int practicalLength = html.Length - practicalStart;
        html.Append("<section aria-labelledby=\"limits-title\"><h2 id=\"limits-title\">Что означает этот отчёт</h2><ul><li>Отдельные показатели характеризуют наблюдаемые системные ресурсы; совпадение по времени не устанавливает причину проблемы.</li><li>Недоступные, ошибочные и пропущенные измерения не заменены нулями.</li><li>");
        Text(html, postAction?.Effect.State is ReportEffectState.ComparableBetter or ReportEffectState.ComparableWithinNoise or ReportEffectState.ComparableWorse
            ? "Выше приведена отдельная сопоставимая серия измерений. Она не доказывает причину или прирост FPS в других условиях."
            : "Сопоставимое измерение до и после изменений не предоставлено: эффект, прирост FPS и восстановление производительности не подтверждены.");
        html.Append("</li><li>Отчёт не включает исходные журналы, сообщения событий, произвольные имена приложений, пользователей, устройств, сетевые адреса или файловые пути.</li></ul></section><footer>Статический локальный отчёт. Для просмотра не требуется подключение к интернету.</footer></main></body></html>");
        var output = html.ToString();
        int totalBytes = Encoding.UTF8.GetByteCount(output);
        bool Fits(int bytes) => bytes <= MaximumUtf8Bytes && bytes - passportBytes <= MaximumLegacyUtf8Bytes;
        if (!Fits(totalBytes) && persistentPressure is not null)
        {
            // Optional same-run emphasis is the only removable new content. Keep the exact
            // pre-existing practical cards and every other report byte; no exception catch,
            // relaxed cap, mutation of receipt, or truncation of legacy diagnostic facts.
            var baseCards = new StringBuilder();
            PracticalMonitoringResolution.AppendHtml(baseCards, PracticalMonitoringResolution.FromDecision(decision,
                includeGenericResourceChoices: workloadChoice is null), workloadChoice is not null);
            string baseline = baseCards.ToString();
            if (baseline.Length < practicalLength)
            {
                html.Remove(practicalStart, practicalLength).Insert(practicalStart, baseline);
                output = html.ToString();
                totalBytes = Encoding.UTF8.GetByteCount(output);
                if (Fits(totalBytes))
                {
                    const string note = "<p class=\"note\">Сравнение окон осталось в Opti: предел HTML.</p>";
                    if (Fits(totalBytes + Encoding.UTF8.GetByteCount(note)))
                    {
                        html.Insert(practicalStart + baseline.Length, note);
                        output = html.ToString();
                        totalBytes = Encoding.UTF8.GetByteCount(output);
                    }
                }
            }
        }
        if (!Fits(totalBytes))
            throw new InvalidOperationException("Monitoring HTML exceeded its fixed UTF-8 output limit.");
        return output;
    }

    private static string PassportFragment(Action<StringBuilder> render, string unavailable)
    {
        try
        {
            var fragment = new StringBuilder(4096);
            render(fragment);
            var text = fragment.ToString();
            if (text.Length != 0 && Encoding.UTF8.GetByteCount(text) <= MaximumPassportFragmentUtf8Bytes) return text;
        }
        catch (Exception) { /* optional projection failure must not discard the original local report */ }
        return unavailable; // fixed local markup, no exception contents, source text or identifiers
    }

    private static void AppendOwnProcess(StringBuilder html, BrainOwnProcessOverhead own)
    {
        html.Append("<h3>Нагрузка самого процесса Opti</h3>")
            .Append("<p>Отдельные снимки во время пассивного вызова Brain. Учитывается весь процесс Opti, включая интерфейс, работу среды выполнения и сборку мусора; последующие анализ и экспорт не входят в этот интервал.</p>")
            .Append("<p>Корректные точки чтения: ");
        Text(html, Int(own.ValidCheckpoints) + " из " + Int(own.AttemptedCheckpoints));
        html.Append(".</p>");
        if (own.ObservationInterrupted)
            html.Append("<p class=\"note\">Наблюдение не завершено штатно. Доступная пара отражает только время до возврата источника; завершение всех фоновых чтений из неё не следует.</p>");
        if (own.ExtensionSkip is { } skip)
        {
            html.Append("<h4>Защита от собственной дополнительной нагрузки Opti</h4><p>");
            Text(html, skip.ShortText + " Одно следующее пятиминутное окно не запущено: 60 запланированных опросов не выполнено. Завершённое окно сохранено.");
            html.Append("</p><dl class=\"summary\">");
            Field(html, "Подтверждённые точки в завершённом окне", Int(skip.CoveredSlots) + " из " + Int(skip.ExpectedSlots));
            if (skip.MinimumTailPercent is double percentage)
                Field(html, "Минимум трёх последних подтверждённых опросов", percentage.ToString("0.##", Ru) + " %");
            if (skip.MinimumTailLatencyMilliseconds is double latency && skip.OwnTransferBytes is long transferred)
            {
                var direction = skip.Trigger == BrainOwnExtensionSkipReceipt.TriggerKind.DiskReadPressure ? "чтения" : "записи";
                Field(html, "Минимум трёх последних опросов задержки " + direction + " дисков с ненулевыми операциями", latency.ToString("0.##", Ru) + " мс");
                Field(html, "Учтённый объём " + direction + " всего процесса Opti", (transferred / 1048576d).ToString("0.###", Ru) + " МиБ");
            }
            if (skip.OwnCpuMillisecondsPerSecond is double cpu)
                Field(html, "CPU всего процесса Opti в точках границ окна", cpu.ToString("0.###", Ru) + " мс/с");
            if (skip.OwnPrivateGrowthBytes is long bytes)
                Field(html, "Рост частной памяти всего процесса Opti", (bytes / 1048576d).ToString("0.###", Ru) + " МиБ");
            html.Append("</dl><p class=\"note\">Настройки и приложения не менялись. Не измерены сэкономленное процессорное время, освобождённая ОЗУ или прирост FPS.</p>");
            if (skip.OwnTransferBytes is not null)
                html.Append("<p class=\"note\">Счётчики всего процесса включают не только физический диск. Не установлены диск, причина задержки или сэкономленный объём ввода-вывода.</p>");
        }
        if (own.State == BrainOwnProcessOverhead.ReceiptState.Unavailable)
        {
            html.Append("<p class=\"note\">Нагрузка процесса не подтверждена: подходящей пары чтений нет. Неизвестное значение не равно нулю.</p>");
            return;
        }
        static string Precise(double? value) => value.HasValue ? value.Value.ToString("0.###", Ru) : "Не подтверждено";
        static string MiB(long? bytes) => Precise(bytes / (1024d * 1024d)) + " МиБ";
        html.Append("<dl class=\"summary\">");
        Field(html, "Интервал между чтениями", Precise(own.ElapsedSeconds) + " с");
        Field(html, "Суммарное процессорное время Opti", Precise(own.CpuMilliseconds) + " мс");
        Field(html, "Процессорное время на секунду", Precise(own.CpuMillisecondsPerSecond) + " мс/с");
        Field(html, "Частная память на старте", MiB(own.FirstPrivateBytes));
        Field(html, "Частная память в конце", MiB(own.LastPrivateBytes));
        Field(html, "Максимум среди прочитанных точек", MiB(own.MaximumObservedPrivateBytes));
        html.Append("</dl><p class=\"note\">Это не дополнительная стоимость именно мониторинга, не процент загрузки всего ПК и не замер кадров. Частная память (Private Bytes) не равна резидентной ОЗУ; максимум точек не является пиком за весь сеанс или доказательством утечки.</p>");
    }

    private static void AppendBrain(StringBuilder html, BrainMonitoringReport report)
    {
        html.Append("<section aria-labelledby=\"brain-title\"><h2 id=\"brain-title\">Opti Brain: весь сеанс наблюдения</h2>");
        if (report.Reason is { } reason)
        {
            html.Append("<p>"); Text(html, BrainObservationPlanner.ReasonText(reason)); html.Append("</p>");
        }
        if (report.OwnProcessOverhead is { } own) AppendOwnProcess(html, own);
        if (report.GameEligibility is { } eligibility)
        {
            html.Append("<h3>Игровой контекст (без изменений)</h3>");
            foreach (var line in BrainGameEligibilityEvidence.DetailLines(eligibility))
            { html.Append("<p>"); Text(html, line); html.Append("</p>"); }
        }
        if (report.Quality != BrainMonitoringReport.ReceiptQuality.CompletedWindowBounds)
        {
            html.Append("<p class=\"note\">Длительность и границы завершённых окон не подтверждены. Сведения о последнем возвращённом окне остаются отдельно.</p></section>");
            return;
        }
        html.Append("<dl class=\"summary\">");
        Field(html, "Завершено пятиминутных окон", Int(report.CompletedWindows!.Value));
        Field(html, "Фактическое время наблюдения", DurationText(TimeSpan.FromSeconds(report.ElapsedSeconds!.Value)));
        Field(html, "Согласованная граница", Int(report.BudgetSeconds!.Value) + " с");
        Field(html, "Продление разрешено", report.ExtensionApproved == true ? "Да" : "Нет");
        Field(html, "Начало завершённых окон (UTC)", Utc(report.OverallStartedUtc!.Value));
        Field(html, "Начало последнего окна (UTC)", Utc(report.FinalWindowStartedUtc!.Value));
        Field(html, "Конец завершённых окон (UTC)", Utc(report.OverallEndedUtc!.Value));
        html.Append("</dl><p>Общий интервал включает промежутки между окнами. Он не означает непрерывное покрытие счётчиков. Таблицы системных показателей и событий последнего окна не суммируются по всему сеансу.</p>");
        if (report.IdleTrend is { } idle)
        {
            html.Append("<h3>Нагрузка и локальный ввод Windows</h3><p>"); Text(html, BrainIdleResolution.CoverageText(idle)); html.Append("</p>");
            if (idle.Summary is { } trend)
            {
                html.Append("<table><thead><tr><th>Относительная минута</th><th>Простой / активность / неизвестно</th><th>Средние ЦП / ОЗУ / commit в простое (совместные)</th><th>Диск в простое: очередь / чтение / запись, мс</th></tr></thead><tbody>");
                foreach (var m in trend.Minutes.Take(60))
                {
                    static string Num(double? n) => n is double value ? value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) : "—";
                    string Counter(MonitoringMetric metric) => m.Idle.Counters.FirstOrDefault(c=>c.Metric==metric) is { } c ? $"{Num(c.Average)} ({c.CoveredSlots})" : "—";
                    html.Append("<tr><td>"); Text(html, (m.MinuteIndex+1).ToString(System.Globalization.CultureInfo.InvariantCulture));
                    html.Append("</td><td>"); Text(html, $"{m.Idle.Slots}/{m.Active.Slots}/{m.Unknown.Slots}");
                    html.Append("</td><td>"); Text(html, $"{Num(m.Idle.CpuAverage)}/{Num(m.Idle.RamAverage)}/{Num(m.Idle.CommitAverage)}% ({m.Idle.CoreCoveredSlots})");
                    html.Append("</td><td>"); Text(html, $"{Counter(MonitoringMetric.DiskQueueLength)} / {Counter(MonitoringMetric.DiskAverageReadLatencyMilliseconds)} / {Counter(MonitoringMetric.DiskAverageWriteLatencyMilliseconds)}"); html.Append("</td></tr>");
                }
                html.Append("</tbody></table><p>Числа в скобках — покрытые опросы. Минуты между отдельными окнами не включены; последовательности не соединяются через разрывы.</p>");
            }
        }
        if (report.IdleProcesses is { } idleProcesses)
        {
            html.Append("<h3>Отдельные показатели процессов (без имён)</h3>");
            foreach(var card in idleProcesses.Cards())
            { html.Append("<p>"); Text(html,card.Title+": "+card.Observed+" "+card.NextTest); html.Append("</p>"); }
        }
        if (report.HardwareBehavior is { } hardware)
        {
            html.Append("<h3>Поздний аппаратный снимок (отдельно от опросов)</h3>");
            // New maxima appear in the independently bounded passport; avoid duplicating
            // them here and exceeding the fixed legacy report bound.
            foreach(var line in hardware.DetailLines(includeLatencyMaxima:false))
            { html.Append("<p>"); Text(html,line); html.Append("</p>"); }
        }
        if (report.SecurityEvidence is not null)
        {
            html.Append("<h3>Локальная сводка безопасности</h3>");
            foreach (var line in report.SecurityDetailLines())
            { html.Append("<p>"); Text(html, line); html.Append("</p>"); }
        }
        if (report.PowerComparison is { } powerComparison)
        {
            html.Append("<p class=\"note\">"); Text(html, PowerSourceEvidence.ComparisonText(powerComparison)); html.Append("</p>");
        }
        if (report.RetainedEvents is { } events)
        {
            html.Append("<h3>События до последнего окна</h3>");
            if (events.Coverage is BrainReliabilityCoverage.NotRecorded or BrainReliabilityCoverage.Invalid)
            {
                html.Append("<p class=\"note\">");
                Text(html, events.Coverage == BrainReliabilityCoverage.NotRecorded
                    ? "Раздельная сводка всего интервала недоступна."
                    : "Раздельная сводка всего интервала и последнего окна не подтверждена.");
                html.Append("</p>");
            }
            else
            {
                html.Append("<p>");
                Text(html, "Источники с чтением доступных записей: " + Int(events.CompleteSources!.Value) + " из " + Int(WindowsReliabilityEvidence.MaximumSourceRows) + ". Сохранность всего периода неизвестна.");
                html.Append("</p>");
                if (events.Earlier!.Count == 0)
                    html.Append("<p>В полученных записях не найдено подходящих событий до начала последнего окна внутри общего интервала; это не подтверждает отсутствие сбоев.</p>");
                if (events.Earlier.Any(r => r.Source is ReliabilitySource.Hardware or ReliabilitySource.Disk or ReliabilitySource.StorageController or ReliabilitySource.FileSystem))
                    html.Append("<p class=\"note\">До начала последнего окна есть записи об оборудовании или накопителе. Сначала проверьте стабильность. Это не доказанная причина.</p>");
                foreach (var row in events.Earlier)
                {
                    var label = SourceRows.Single(s => s.Source == row.Source).Label;
                    html.Append("<p>");
                    Text(html, label + ", код " + row.EventId.ToString(CultureInfo.InvariantCulture) + ": до последнего окна " + Int(row.EarlierRecords)
                        + ", в последнем " + Int(row.FinalWindowRecords) + ", во всём интервале " + Int(row.OverallRecords) + "."
                        + (row.State == ReliabilityQueryState.CompleteRetained ? "" : " Источник прочитан неполностью."));
                    html.Append("</p>");
                }
                html.Append("<p>Это записи, не отдельные сбои и не доказательство причины. Они могут описывать одно событие.</p>");
            }
        }
        if (report.WorkloadResources is not null)
        {
            html.Append("<h3>Отдельный замер ресурсов приложений</h3>");
            foreach (var line in report.WorkloadDetailLines())
            {
                html.Append("<p>"); Text(html, line); html.Append("</p>");
            }
        }
        if (report.GpuResources is { } gpu)
        {
            html.Append("<h3>Отдельный снимок памяти видеоадаптеров</h3>");
            foreach (var line in gpu.DetailLines())
            {
                html.Append("<p>"); Text(html, line); html.Append("</p>");
            }
        }
        html.Append("</section>");
    }

    private readonly record struct SessionValidation(bool LedgerValid, bool UtcValid, bool ElapsedValid);

    private static SessionValidation ValidateSession(MonitoringResult result)
    {
        int expected = result.Duration switch { MonitoringDuration.Minutes5 => 60, MonitoringDuration.Minutes20 => 240,
            MonitoringDuration.Minutes30 => 360, MonitoringDuration.Minutes60 => 720, _ => 0 };
        bool ledger = expected > 0 && result.SamplingInterval == TimeSpan.FromSeconds(5) && result.ExpectedSamples == expected &&
            result.AttemptedSamples >= 0 && result.SkippedSamples >= 0 &&
            (long)result.AttemptedSamples + result.SkippedSamples <= expected &&
            (result.Cancelled || (long)result.AttemptedSamples + result.SkippedSamples == expected) &&
            result.Elapsed >= TimeSpan.Zero && (result.Cancelled || (expected > 0 && result.Elapsed >= TimeSpan.FromMinutes((int)result.Duration)));
        bool elapsed = result.Elapsed >= TimeSpan.Zero && result.Elapsed <= TimeSpan.FromHours(24);
        bool utc = SafeDate(result.StartedUtc) && SafeDate(result.EndedUtc) && result.StartedUtc <= result.EndedUtc;
        return new(ledger, utc, elapsed);
    }

    private static Dictionary<MonitoringMetric, MonitoringMetricSummary> ValidMetrics(MonitoringResult result)
    {
        var rows = new Dictionary<MonitoringMetric, MonitoringMetricSummary>();
        if (result.Metrics is null) return rows;
        int count = result.Metrics.Count;
        if (count is < 0 or > MaximumMetrics) return rows;
        var seen = new HashSet<MonitoringMetric>();
        for (int i = 0; i < count; ++i)
        {
            var metric = result.Metrics[i];
            if (metric is null || !Enum.IsDefined(metric.Metric)) continue;
            if (!seen.Add(metric.Metric)) { rows.Remove(metric.Metric); continue; }
            if (ValidMetric(metric, result.ExpectedSamples, result.AttemptedSamples)) rows.Add(metric.Metric, metric);
        }
        return rows;
    }

    private static bool ValidMetric(MonitoringMetricSummary metric, int expected, int attempted)
    {
        if (!Enum.IsDefined(metric.Availability) || metric.ValidSamples < 0 || metric.UnavailableSamples < 0 ||
            metric.UnknownSamples < 0 || metric.FailedSamples < 0 || metric.ValidSamples > expected ||
            (long)metric.ValidSamples + metric.UnavailableSamples + metric.UnknownSamples + metric.FailedSamples != attempted ||
            !double.IsFinite(metric.CoveragePercent) || Math.Abs(metric.CoveragePercent - 100.0 * metric.ValidSamples / expected) > 1e-8)
            return false;
        var state = metric.ValidSamples > 0
            ? metric.ValidSamples == expected ? MonitoringAvailability.Available : MonitoringAvailability.Partial
            : metric.FailedSamples > 0 ? MonitoringAvailability.Failed : metric.UnknownSamples > 0 || attempted == 0 ? MonitoringAvailability.Unknown : MonitoringAvailability.Unavailable;
        if (metric.Availability != state) return false;
        if (metric.Metric == MonitoringMetric.GpuUtilizationPercent &&
            (metric.ValidSamples != 0 || metric.UnavailableSamples != attempted)) return false;
        if (metric.ValidSamples == 0) return metric.Minimum is null && metric.Average is null && metric.Maximum is null;
        if (metric.Minimum is not double min || metric.Average is not double avg || metric.Maximum is not double max ||
            !ValidNumber(metric.Metric, min) || !ValidNumber(metric.Metric, avg) || !ValidNumber(metric.Metric, max)) return false;
        return min <= avg && avg <= max && (metric.ValidSamples != 1 || min == avg && avg == max);
    }

    private static bool ValidNumber(MonitoringMetric metric, double value) => double.IsFinite(value) && value >= 0 &&
        value <= MaximumNumericValue && (metric switch
        {
            MonitoringMetric.CpuPercent or MonitoringMetric.DpcPercent or MonitoringMetric.InterruptPercent or
            MonitoringMetric.MemoryUsedPercent or MonitoringMetric.CommitUsedPercent => value <= 100,
            MonitoringMetric.CpuUtilityPercentOfNominalCapacity => value <= 1000,
            MonitoringMetric.GpuUtilizationPercent => false,
            _ => true
        });

    private static void AppendReliability(StringBuilder html, MonitoringResult result, ReliabilityResult? reliability, SessionValidation validated)
    {
        html.Append("<section aria-labelledby=\"events-title\"><h2 id=\"events-title\">События Windows</h2><p>Это числа подходящих записей в прочитанных журналах, а не число уникальных инцидентов или установленные причины. Периоды «7 суток», «24 часа» и «во время наблюдения» пересекаются; складывать их нельзя. Отсутствие прочитанных событий не доказывает отсутствие сбоев.</p>");
        if (reliability is null)
        { html.Append("<p class=\"note\">Результат чтения журналов не предоставлен.</p></section>"); return; }
        if (!validated.LedgerValid || !validated.UtcValid || !SafeDate(reliability.ReadThroughUtc) ||
            reliability.MonitoringStartedUtc != result.StartedUtc || reliability.MonitoringEndedUtc != result.EndedUtc ||
            reliability.ReadThroughUtc != result.EndedUtc || reliability.MonitoringEndedUtc - reliability.MonitoringStartedUtc > TimeSpan.FromHours(2))
        { html.Append("<p class=\"note\">Время выборки не совпадает с временем подтверждённого наблюдения. Связанные числа событий не включены.</p></section>"); return; }
        var rows = ValidSources(reliability);
        html.Append("<p>События учитываются до "); Text(html, Utc(reliability.ReadThroughUtc));
        html.Append(". Неполная выборка показывает только найденные записи; число может быть больше.</p>")
            .Append("<div class=\"table-wrap\" role=\"region\" aria-label=\"Таблица событий Windows, прокрутка\" tabindex=\"0\"><table><caption>Известные источники и ID событий</caption><thead><tr><th scope=\"col\">Источник</th><th scope=\"col\">ID события</th><th scope=\"col\">7 суток</th><th scope=\"col\">24 часа</th><th scope=\"col\">Во время наблюдения</th><th scope=\"col\">Последняя запись (UTC)</th><th scope=\"col\">Состояние выборки</th></tr></thead><tbody>");
        foreach (var (source, label) in SourceRows)
        {
            if (!rows.TryGetValue(source, out var row)) { EmptyEventRow(html, label, "Нет корректной выборки"); continue; }
            var status = SourceStateLabel(row.State);
            if (row.Events.Count == 0)
            { EmptyEventRow(html, label, row.State == ReliabilityQueryState.CompleteRetained ? status + ". Нет подходящих записей." : status + ". Нет подтверждённых прочитанных записей."); continue; }
            foreach (var e in row.Events)
            {
                html.Append("<tr><th scope=\"row\">"); Text(html, label); html.Append("</th>");
                Cell(html, Int(e.EventId)); Cell(html, Int(e.Count7d)); Cell(html, Int(e.Count24h)); Cell(html, Int(e.CountDuring));
                Cell(html, Utc(e.LatestUtc!.Value)); Cell(html, status); html.Append("</tr>");
            }
        }
        html.Append("</tbody></table></div><p class=\"note\">Полная выборка означает только доступные сохранённые записи по фиксированным ID; история может быть очищена, усечена или недоступна. Сообщения и полезная нагрузка событий не читаются в этом отчёте.</p></section>");
    }

    private static Dictionary<ReliabilitySource, ReliabilitySourceSummary> ValidSources(ReliabilityResult reliability)
    {
        var rows = new Dictionary<ReliabilitySource, ReliabilitySourceSummary>();
        if (reliability.Sources is null) return rows;
        int count = reliability.Sources.Count;
        if (count is < 0 or > MaximumSources) return rows;
        var seen = new HashSet<ReliabilitySource>();
        for (int i = 0; i < count; ++i)
        {
            var row = reliability.Sources[i];
            if (row is null || !Enum.IsDefined(row.Source)) continue;
            if (!seen.Add(row.Source)) { rows.Remove(row.Source); continue; }
            if (ValidatedSource(row, reliability) is { } frozen) rows.Add(row.Source, frozen);
        }
        return rows;
    }

    private static ReliabilitySourceSummary? ValidatedSource(ReliabilitySourceSummary row, ReliabilityResult reliability)
    {
        // A source has at most five allowlisted IDs, and each validated reader accepts at most 128 records.
        if (!Enum.IsDefined(row.State) || row.Events is null) return null;
        int count = row.Events.Count;
        if (count is < 0 or > 5) return null;
        if (row.Source == ReliabilitySource.DnsClient && count > 0 &&
            row.State is ReliabilityQueryState.Unavailable or ReliabilityQueryState.AccessDenied) return null;
        var frozen = new List<ReliabilityEventCount>(count);
        var seenIds = new HashSet<int>();
        int total = 0;
        var through = reliability.ReadThroughUtc;
        for (int i = 0; i < count; ++i)
        {
            var e = row.Events[i];
            if (e is null || !WindowsReliabilityEvidence.IsAllowed(row.Source, e.EventId) || !seenIds.Add(e.EventId) ||
                e.Count7d is <= 0 or > WindowsReliabilityEvidence.MaximumRecordsPerSource || e.Count24h < 0 || e.CountDuring < 0 ||
                e.CountDuring > e.Count24h || e.Count24h > e.Count7d || e.LatestUtc is not DateTimeOffset latest ||
                !SafeDate(latest) || latest < through.AddDays(-7) || latest > through ||
                (e.Count24h > 0) != (latest >= through.AddDays(-1)) ||
                (e.CountDuring > 0) != (latest >= reliability.MonitoringStartedUtc)) return null;
            total += e.Count7d;
            if (total > WindowsReliabilityEvidence.MaximumRecordsPerSource) return null;
            frozen.Add(e);
        }
        return row with { Events = Array.AsReadOnly(frozen.ToArray()) };
    }

    private static void EmptyEventRow(StringBuilder html, string label, string status)
    {
        html.Append("<tr><th scope=\"row\">"); Text(html, label); html.Append("</th>");
        for (int i = 0; i < 5; ++i) Cell(html, "—");
        Cell(html, status); html.Append("</tr>");
    }

    private static void AppendBrowserMemory(StringBuilder html, BrowserMemoryReportProjection.Summary summary)
    {
        html.Append("<section aria-labelledby=\"browser-memory-title\"><h2 id=\"browser-memory-title\">Срез памяти браузеров</h2>")
            .Append("<p>Отдельный моментальный локальный срез, а не наблюдение за процессами во время всего замера. Группы определены только по фиксированным именам исполняемых файлов; подлинность и роль процесса не подтверждены. Причина фризов не установлена.</p>");
        if (!summary.InputValid)
        { html.Append("<p class=\"note\">Корректный агрегированный срез не подтверждён. Числа не включены.</p></section>"); return; }
        html.Append("<dl class=\"summary\">");
        Field(html, "Время среза (UTC)", summary.CapturedAtUtc is { } capture ? Utc(capture) : "Не подтверждено");
        Field(html, "Длительность чтения", Int(summary.ElapsedMilliseconds!.Value) + " мс");
        Field(html, "Процессы в перечне", Int(summary.EnumeratedProcesses!.Value));
        Field(html, "Попытки / стабильные чтения", Int(summary.AttemptedProcesses!.Value) + " / " + Int(summary.StableProcesses!.Value));
        Field(html, "Не подтверждено / без попытки", Int(summary.FailedProcesses!.Value) + " / " + Int(summary.UnattemptedProcesses!.Value));
        html.Append("</dl><p class=\"note\">");
        Text(html, "Подтверждённые чтения из " + Int(summary.EnumeratedProcesses!.Value) + " учтённых процессов: частная резидентная память — " +
            Int(summary.PrivateResidentCovered!.Value) + "; частный commit — " + Int(summary.PrivateCommitCovered!.Value) +
            "; рабочий набор — " + Int(summary.WorkingSetCovered!.Value) + ".");
        html.Append("</p>");
        if (summary.EnumerationSucceeded != true)
            html.Append("<p class=\"note\">Перечисление процессов не подтверждено. Пустой результат не означает отсутствие браузеров.</p>");
        else if (summary.EnumerationComplete != true || summary.BudgetReached == true)
            html.Append("<p class=\"note\">Срез неполный: показаны только учтённые и прочитанные процессы.</p>");
        html.Append("<p>Частная резидентная память — физические страницы, принадлежащие процессу. Частный commit — выделенная частная виртуальная память, не обязательно находящаяся в ОЗУ. Суммарный рабочий набор включает общие страницы, которые могут считаться несколько раз. Эти величины нельзя складывать или подменять друг другом.</p>")
            .Append("<p class=\"note\">Значения — суммы по процессам с подтверждённым чтением; покрытие указывает число таких процессов из учтённых в группе. Неизвестное значение не равно нулю.</p>");
        if (summary.LargestPrivateResidentBytes is { Count: > 0 } || summary.LargestPrivateCommitBytes is { Count: > 0 })
        {
            html.Append("<h3>Крупнейшие анонимные значения по всем прочитанным процессам</h3><p class=\"note\">До пяти значений в каждом независимо отсортированном списке. Позиции двух списков не сопоставляются и не обозначают один и тот же процесс или браузер. Это не полный список и не суммарная память.</p><dl class=\"summary\">");
            Field(html, "Частная резидентная, МиБ", AnonymousLargest(summary.LargestPrivateResidentBytes));
            Field(html, "Частный commit, МиБ", AnonymousLargest(summary.LargestPrivateCommitBytes));
            html.Append("</dl>");
        }
        if (summary.Browsers is not { Count: > 0 } groups)
        { html.Append("<p class=\"note\">Подтверждённых групп из фиксированного списка нет; это не доказывает отсутствие браузеров.</p></section>"); return; }
        html.Append("<div class=\"table-wrap\" role=\"region\" aria-label=\"Таблица среза памяти браузеров, прокрутка\" tabindex=\"0\"><table><caption>Группы и покрытие моментального среза</caption><thead><tr><th scope=\"col\">Группа</th><th scope=\"col\">Учтено / попытка / стабильно</th><th scope=\"col\">Частная резидентная, МиБ</th><th scope=\"col\">Частный commit, МиБ</th><th scope=\"col\">Рабочий набор с общими страницами, МиБ</th></tr></thead><tbody>");
        foreach (var group in groups)
        {
            html.Append("<tr><th scope=\"row\">"); Text(html, BrowserLabel(group.Kind)); html.Append("</th>");
            Cell(html, Int(group.EnumeratedProcesses) + " / " + Int(group.AttemptedProcesses) + " / " + Int(group.StableProcesses));
            BrowserMetricCell(html, group.PrivateResident, group.EnumeratedProcesses);
            BrowserMetricCell(html, group.PrivateCommit, group.EnumeratedProcesses);
            BrowserMetricCell(html, group.SharedInclusiveWorkingSet, group.EnumeratedProcesses);
            html.Append("</tr>");
        }
        html.Append("</tbody></table></div>");
        if (summary.EnumerationSucceeded == true && summary.CapturedAtUtc is not null &&
            groups.Any(g => g.Kind == BrowserMemoryReportProjection.Kind.Chrome && g.StableProcesses > 0))
        {
            html.Append("<p class=\"note\">"); Text(html, ProcessMemoryEvidence.ChromeReviewHint);
            html.Append("</p><p>"); Text(html, ProcessMemoryEvidence.ChromeManualDetail);
            html.Append(" Данные о вкладках и расширениях в Opti не собраны.</p>");
        }
        html.Append("</section>");
    }

    private static string AnonymousLargest(IReadOnlyList<long>? values) => values is { Count: > 0 }
        ? string.Join("; ", values.Select(bytes => Number(bytes / 1048576d))) : "Нет измеренных значений";

    private static void BrowserMetricCell(StringBuilder html, BrowserMemoryReportProjection.Metric metric, int enumerated)
    {
        html.Append("<td>");
        Text(html, metric.SumBytes is { } bytes ? Number(bytes / 1048576d) : "—");
        html.Append("<span class=\"detail\">"); Text(html, Int(metric.CoveredProcesses) + " / " + Int(enumerated) + " процессов");
        html.Append("</span></td>");
    }

    private static string BrowserLabel(BrowserMemoryReportProjection.Kind kind) => kind switch
    {
        BrowserMemoryReportProjection.Kind.Chrome => "Chrome", BrowserMemoryReportProjection.Kind.Edge => "Edge",
        BrowserMemoryReportProjection.Kind.Firefox => "Firefox", BrowserMemoryReportProjection.Kind.Brave => "Brave",
        BrowserMemoryReportProjection.Kind.Opera => "Opera", BrowserMemoryReportProjection.Kind.Vivaldi => "Vivaldi",
        BrowserMemoryReportProjection.Kind.Chromium => "Chromium", _ => "Неуточнённая группа",
    };

    private static void AppendReview(StringBuilder html, MonitoringFindingsCounts? findings, MonitoringReviewedActionCounts? reviewedActions, MonitoringPostActionReport? postAction, string namedActionsHtml)
    {
        html.Append("<section aria-labelledby=\"review-title\"><h2 id=\"review-title\">Проверка настроек и действия</h2>");
        if (findings is not null && ValidCount(findings.Advice) && ValidCount(findings.Important) && ValidCount(findings.Critical) &&
            ValidCount(findings.ProposedChanges))
        {
            html.Append("<h3>Сводка проверки конфигурации</h3><dl class=\"summary\">");
            Field(html, "Советы", Int(findings.Advice)); Field(html, "Важные замечания", Int(findings.Important));
            Field(html, "Критические замечания", Int(findings.Critical)); Field(html, "Предложенные изменения", Int(findings.ProposedChanges));
            html.Append("</dl><p>Предложение не означает применение или установленную причину проблемы.</p>");
        }
        else html.Append("<p class=\"note\">Подтверждённая сводка проверки конфигурации не предоставлена.</p>");
        if (postAction is not null) AppendPostAction(html, postAction, namedActionsHtml);
        else if (reviewedActions is not null && ValidCount(reviewedActions.Reviewed) && ValidCount(reviewedActions.Applied) &&
            ValidCount(reviewedActions.Skipped) && ValidCount(reviewedActions.Failed) && ValidCount(reviewedActions.RolledBack) &&
            (long)reviewedActions.Applied + reviewedActions.Skipped + reviewedActions.Failed == reviewedActions.Reviewed &&
            reviewedActions.RolledBack <= reviewedActions.Applied)
        {
            html.Append("<h3>Подтверждённые действия</h3><dl class=\"summary\">");
            Field(html, "Рассмотрено", Int(reviewedActions.Reviewed)); Field(html, "Подтверждённые записи изменений", Int(reviewedActions.Applied));
            Field(html, "Пропущено", Int(reviewedActions.Skipped)); Field(html, "Не удалось", Int(reviewedActions.Failed));
            Field(html, "Из применённых отменено", Int(reviewedActions.RolledBack));
            html.Append("</dl><p>Запись об изменении не является подтверждением улучшения производительности. Откат использует прежние значения из журнала Opti, а не стандартные настройки Windows.</p>");
        }
        else html.Append("<p class=\"note\">Подтверждённые пользовательские действия не предоставлены. Наблюдение само настройки не изменяет и не устанавливает их происхождение.</p>");
        html.Append("</section>");
    }

    private static void AppendPostAction(StringBuilder html, MonitoringPostActionReport postAction, string namedActionsHtml)
    {
        html.Append("<h3>Что удалось подтвердить при применении</h3>");
        if (postAction.Actions is { } a)
        {
            html.Append("<p>Итоги фактически возвращённого отчёта, а не предложенного плана. Повторное чтение подтвердило значения на момент применения; это не подтверждение текущего состояния или выигрыша производительности.</p><dl class=\"summary\">");
            Field(html, "Рассмотрено действий", Int(a.ReviewedFixes));
            Field(html, "Подтверждено при применении", Int(a.ConfirmedAtApplyFixes));
            Field(html, "Без записи новых значений", Int(a.NoChangeFixes));
            Field(html, "Пропущено", Int(a.SkippedFixes));
            Field(html, "Не подтверждено повторным чтением", Int(a.UnverifiedFixes));
            Field(html, "Ошибка применения", Int(a.FailedFixes));
            Field(html, "Записей у полностью подтверждённых действий", Int(a.ConfirmedAtApplyChangeRecords));
            Field(html, "Неподтверждённые записи", Int(a.UnverifiedChangeRecords));
            Field(html, "Остались записи после ошибки", Int(a.RemainingRecordsAfterFailure));
            html.Append("</dl><p class=\"note\">Число действий и число строк журнала — разные единицы. Не каждое действие меняет что-либо; число строк не обязательно равно числу отдельных настроек.</p>");
            html.Append(namedActionsHtml);
            if (a.UnrecordedReadbackCount > 0)
            { html.Append("<p class=\"note\">"); Text(html, "Не подтверждено сохранение отметок повторного чтения в журнале: " + Int(a.UnrecordedReadbackCount) + ". Это отдельная неопределённость записи доказательства; не повторяйте применение ради отметки."); html.Append("</p>"); }
            if (a.RestorePointWarningReported) html.Append("<p class=\"note\">Создание точки восстановления не подтверждено.</p>");
            else if (a.RestorePointReported) html.Append("<p>В отчёте применения есть подтверждение создания точки восстановления.</p>");
            if (a.Compensation.AttemptedFixes > 0 || a.Compensation.IncompleteFixes > 0)
            {
                html.Append("<h4>Восстановление после ошибки применения</h4><dl class=\"summary\">");
                Field(html, "Попыток восстановления действий", Int(a.Compensation.AttemptedFixes));
                Field(html, "Не завершено", Int(a.Compensation.IncompleteFixes));
                RollbackFields(html, a.Compensation.Receipt);
                html.Append("</dl><p class=\"note\">Восстановление записей после ошибки не означает, что исходное действие применилось.</p>");
            }
        }
        else html.Append(postAction.ApplyState == ReportReceiptState.InvalidOrMismatched
            ? "<p class=\"note\">Отчёт применения не подтверждён для этой сессии. Числа действий не включены.</p>"
            : "<p class=\"note\">Исходный отчёт применения не предоставлен. Числа действий неизвестны.</p>");
        if (postAction.AwaitingReboot) html.Append("<p class=\"note\">Ожидается перезагрузка и повторная проверка.</p>");
        else if (postAction.PostRebootUnconfirmed) html.Append("<p class=\"note\">Подтверждённая проверка после перезагрузки недоступна.</p>");
        else if (postAction.PostReboot is { } p)
        {
            html.Append("<h4>Проверка после перезагрузки</h4><dl class=\"summary\">");
            Field(html, "Подтверждено состояний", Int(p.ConfirmedTargets)); Field(html, "Не совпало", Int(p.NotApplied));
            Field(html, "Ошибки чтения", Int(p.ReadErrors)); Field(html, "Зарегистрированные аварийные события", Int(p.ReportedCrashEvents));
            html.Append("</dl><p class=\"note\">События после записи не доказывают, что изменение их вызвало.</p>");
        }
        if (postAction.Rollback is { } r)
        {
            html.Append("<h4>Отдельный откат</h4><dl class=\"summary\">"); RollbackFields(html, r); html.Append("</dl>");
            html.Append("<p class=\"note\">Цели восстановления и снятые слои журнала — не число отменённых действий. Не вычитаем их из первоначального отчёта применения и не утверждаем состояние остальных настроек.</p>");
        }
        else if (postAction.RollbackState == ReportReceiptState.InvalidOrMismatched) html.Append("<p class=\"note\">Отдельный откат нельзя подтвердить по этому отчёту.</p>");
        if (postAction.RollbackRecorded) html.Append("<p class=\"note\">В сессии отмечен откат; первоначальные подтверждения не означают, что изменения действуют сейчас.</p>");
        html.Append("<h3>Измеримый эффект</h3><p>"); Text(html, MonitoringPostActionReport.EffectText(postAction.Effect.State)); html.Append("</p>");
        if (postAction.Effect is { Metrics: { Count: > 0 } rows, Source: { } source, BeforeRuns: { } b, AfterRuns: { } after })
        {
            html.Append("<p>"); Text(html, source switch
            {
                ReportEffectSource.BenchmarkSceneIntervals => "Opti.Bench: сопоставление интервалов синтетической тестовой сцены, не FPS игры.",
                ReportEffectSource.PresentMonIntervals => "PresentMon: сопоставление интервалов вызовов представления; это не подтверждение частоты показанных кадров.",
                _ => "ETW: сопоставление интервалов вызовов Present; не частота показанных кадров и не новая запись нативного захвата."
            }); html.Append(" "); Text(html, "Надёжных прогонов до / после: " + Int(b) + " / " + Int(after) + "."); html.Append("</p>");
            html.Append("<div class=\"table-wrap\" role=\"region\" aria-label=\"Сопоставление интервалов до и после\" tabindex=\"0\"><table><caption>Сопоставимые показатели отдельной серии</caption><thead><tr><th scope=\"col\">Показатель</th><th scope=\"col\">До</th><th scope=\"col\">После</th><th scope=\"col\">Результат</th></tr></thead><tbody>");
            foreach (var row in rows)
            {
                html.Append("<tr><th scope=\"row\">"); Text(html, row.Metric switch
                {
                    ReportEffectMetric.AverageIntervalRate => "Средняя частота интервалов, 1/с",
                    ReportEffectMetric.SlowestOnePercentRate => "Частота худшего 1 % интервалов, 1/с",
                    _ => "Интервал p99, мс"
                }); html.Append("</th>"); Cell(html, Number(row.Before)); Cell(html, Number(row.After));
                Cell(html, row.Verdict switch { ReportMetricVerdict.Better => "Лучше", ReportMetricVerdict.Worse => "Хуже", _ => "В пределах шума" }); html.Append("</tr>");
            }
            html.Append("</tbody></table></div>");
        }
    }

    private static void RollbackFields(StringBuilder html, ReportRollbackCounts counts)
    {
        Field(html, "Подтверждено восстановленных целей", Int(counts.RestoredTargets));
        Field(html, "Снято перекрытых слоёв без перезаписи", Int(counts.SupersededLayers));
        Field(html, "Оставлено из-за внешних изменений", Int(counts.ExternalConflictLayers));
        Field(html, "Ошибки", Int(counts.ErrorEntries));
    }

    private static string AvailabilityLabel(MonitoringAvailability value) => value switch
    {
        MonitoringAvailability.Available => "Полное покрытие", MonitoringAvailability.Partial => "Частичное покрытие",
        MonitoringAvailability.Unavailable => "Недоступно", MonitoringAvailability.Unknown => "Не подтверждено",
        MonitoringAvailability.Failed => "Ошибка чтения", _ => "Нет корректной строки"
    };
    private static string SourceStateLabel(ReliabilityQueryState state) => state switch
    {
        ReliabilityQueryState.CompleteRetained => "Прочитаны доступные записи", ReliabilityQueryState.PartialLimit => "Частично: достигнут лимит",
        ReliabilityQueryState.AccessDenied => "Нет доступа", ReliabilityQueryState.Unavailable => "Недоступно",
        ReliabilityQueryState.Failed => "Ошибка чтения", ReliabilityQueryState.Cancelled => "Чтение остановлено",
        ReliabilityQueryState.BudgetExceeded => "Частично: предел времени", _ => "Нет корректной выборки"
    };
    private static bool ValidCount(int value) => value is >= 0 and <= MaximumReviewCount;
    private static bool SafeDate(DateTimeOffset value) => value.UtcDateTime.Year is >= 2000 and <= 2100;
    private static string Utc(DateTimeOffset value) => value.UtcDateTime.ToString("dd.MM.yyyy HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
    private static string DurationText(TimeSpan value) => ((int)value.TotalHours).ToString("00", CultureInfo.InvariantCulture) + ":" +
        value.Minutes.ToString("00", CultureInfo.InvariantCulture) + ":" + value.Seconds.ToString("00", CultureInfo.InvariantCulture);
    private static string Int(int value) => value.ToString("N0", Ru);
    private static string Number(double? value) => value is not double n || !double.IsFinite(n) ? "—" :
        n != 0 && (n < 0.001 || n >= 1e9) ? n.ToString("0.###E+0", Ru) : n.ToString("#,0.###", Ru);
    private static void Text(StringBuilder html, string text) => html.Append(WebUtility.HtmlEncode(text));
    private static void Cell(StringBuilder html, string text) { html.Append("<td>"); Text(html, text); html.Append("</td>"); }
    private static void Field(StringBuilder html, string name, string text)
    { html.Append("<div><dt>"); Text(html, name); html.Append("</dt><dd>"); Text(html, text); html.Append("</dd></div>"); }

    private const string Css = """
:root { color-scheme: light dark; --bg:#f7f8fa; --surface:#fff; --text:#20232b; --muted:#525963; --line:#d8dce2; --accent:#2050ab; }
@media (prefers-color-scheme:dark) { :root { --bg:#17191e; --surface:#202229; --text:#f2f3f5; --muted:#c0c5ce; --line:#41454f; --accent:#a9c5ff; } }
* { box-sizing:border-box; } body { margin:0; color:var(--text); background:var(--bg); font-family:"Segoe UI",system-ui,sans-serif; font-size:16px; line-height:1.55; }
main { max-width:1100px; margin:0 auto; padding:32px clamp(16px,4vw,48px) 48px; } header { border-bottom:1px solid var(--line); padding-bottom:22px; }
.brand { font-size:16px; font-weight:700; color:var(--accent); margin:0 0 8px; } h1 { font-size:clamp(27px,4vw,36px); letter-spacing:-.02em; line-height:1.2; margin:0 0 10px; }
h2 { font-size:23px; margin:0 0 10px; line-height:1.3; } h3 { font-size:18px; margin:22px 0 8px; } p { margin:8px 0 12px; } .lead { max-width:66ch; color:var(--muted); }
section { margin-top:28px; } section + section { padding-top:24px; border-top:1px solid var(--line); }
.summary { display:grid; grid-template-columns:repeat(auto-fit,minmax(210px,1fr)); gap:12px 24px; margin:18px 0; }
.summary div { border-bottom:1px solid var(--line); padding:0 0 9px; } dt { font-size:14px; color:var(--muted); } dd { margin:3px 0 0; font-weight:600; overflow-wrap:anywhere; }
.table-wrap { background:var(--surface); border:1px solid var(--line); overflow-x:auto; max-width:100%; } .table-wrap:focus { outline:2px solid var(--accent); outline-offset:3px; }
table { border-collapse:collapse; width:100%; text-align:left; font-variant-numeric:tabular-nums; } caption { text-align:left; font-weight:600; padding:12px 10px; border-bottom:1px solid var(--line); }
th,td { vertical-align:top; border-bottom:1px solid var(--line); padding:11px 10px; font-size:14px; overflow-wrap:normal; } thead th { font-weight:600; background:var(--bg); }
th[scope=row] { min-width:185px; max-width:310px; font-weight:600; } td { min-width:70px; } tr:last-child > * { border-bottom:0; }
.detail { display:block; font-size:13px; font-weight:400; color:var(--muted); margin-top:4px; min-width:120px; } .note { color:var(--muted); font-size:14px; }
ul { margin:8px 0; padding-left:1.5em; } li + li { margin-top:8px; } footer { border-top:1px solid var(--line); margin-top:32px; padding-top:16px; color:var(--muted); font-size:13px; }
@media (max-width:540px) { main { padding-top:20px; } .summary { grid-template-columns:1fr; gap:9px; } th,td { padding:9px 8px; } }
@media (forced-colors:active) { .table-wrap:focus { outline:2px solid Highlight; } }
@media print { :root { color-scheme:light; --bg:#fff; --surface:#fff; --text:#000; --muted:#222; --line:#777; --accent:#000; } body { font-size:11pt; } main { max-width:none; padding:0; } .table-wrap { overflow:visible; } th,td { font-size:9pt; min-width:0!important; max-width:none!important; padding:4px; overflow-wrap:anywhere; } .detail { min-width:0; font-size:8pt; } tr { break-inside:avoid; } }
""";
}
