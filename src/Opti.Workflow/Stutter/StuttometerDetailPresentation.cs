using System.Globalization;
using System.Net;
using System.Text;

namespace Opti.Workflow.Stutter;

public static class StuttometerDetailPresentation
{
    public static string CategoryText(StuttometerReportedCategory category) => category switch
    {
        StuttometerReportedCategory.DpcIsrSpike => "DPC/ISR",
        StuttometerReportedCategory.DiskIoStall => "Ввод-вывод диска",
        StuttometerReportedCategory.ContextSwitchInterference => "Переключение контекста",
        StuttometerReportedCategory.GpuPipelineStall => "Графический конвейер",
        StuttometerReportedCategory.DwmCompositorStall => "Композитор Windows",
        StuttometerReportedCategory.PageFaultStall => "Страничные ошибки памяти",
        StuttometerReportedCategory.ThermalThrottle => "Температурное ограничение",
        StuttometerReportedCategory.AntimalwareInterference => "Сканирование защиты",
        StuttometerReportedCategory.D3d12ShaderPsoCompilationStall => "Компиляция шейдеров/PSO D3D12",
        StuttometerReportedCategory.VramExhaustionPagingStall => "Подкачка видеопамяти",
        StuttometerReportedCategory.VirtualMemoryAllocationStall => "Выделение виртуальной памяти",
        StuttometerReportedCategory.LowMemoryWorkingSetTrimStall => "Сокращение рабочего набора памяти",
        StuttometerReportedCategory.PhysicalMemoryAllocationLatency => "Выделение физической памяти",
        StuttometerReportedCategory.FramePacingJudder => "Неровный ритм кадров",
        StuttometerReportedCategory.UnprofiledHardwareOrSmiStall => "Непрофилированная аппаратная пауза / SMI",
        StuttometerReportedCategory.InsufficientEvidence => "Недостаточно данных",
        StuttometerReportedCategory.OtherHypothesis => "Прочее по классификатору",
        StuttometerReportedCategory.GameEngine => "Игровой движок",
        StuttometerReportedCategory.DwmComposition => "Композиция рабочего стола",
        StuttometerReportedCategory.ExternalContention => "Внешняя нагрузка",
        StuttometerReportedCategory.UnknownAttribution => "Неизвестная атрибуция",
        _ => "Неизвестная категория",
    };

    private static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
    private static string Gap(StuttometerLocalProcessRow row) => row.MaxReportedGapMs is double ms && double.IsFinite(ms) && ms >= 0
        ? $"макс. указанная длительность срабатывания {Number(ms)} мс (данные {row.KnownGapCount}/{row.FrameLikeCount})"
        : "длительность срабатывания неизвестна";
    private static string Labels(StuttometerLocalProcessRow row)
    {
        var parts = row.Hypotheses.Select(x => $"{CategoryText(x.Category)}: {x.Count}").ToList();
        if (row.UnknownHypothesisCount > 0) parts.Add($"неопределённая метка: {row.UnknownHypothesisCount}");
        return parts.Count == 0 ? "Метки классификатора неизвестны." : string.Join("; ", parts) + ".";
    }

    public static string Coverage(StuttometerLocalDetailBreakdown d)
    {
        var lines = new List<string>
        {
            $"Подробные записи: {d.FrameLikeReports} срабатываний DXGI (события, похожие на кадровые интервалы), {d.AudioReports} аудиозаписей, {d.OtherOrUnrecognizedReports} других/нераспознанных из {d.DetailCount}.",
            $"Распределено по безопасным именам процессов: {d.NamedFrameReports} из {d.FrameLikeReports} кадровых срабатываний; без имени: {d.UnattributedFrameReports}; вне лимита списка: {d.OmittedFrameReports}.",
            "Запись DXGI не подтверждает показ кадра, FPS или причину фриза; это срабатывания по условию обнаружения, не непрерывная кадровая серия.",
        };
        if (d.AudioReports > 0) lines.Add(d.SumReportedGlitchCount is long audio
            ? $"Аудио: {d.AudioReports} отдельных записей; сумма указанных счётчиков underrun/glitch: {audio} (данные {d.AudioRowsWithKnownGlitchCount}/{d.AudioReports}). Не прибавляется к кадровым событиям; источник аудио и причина неизвестны."
            : $"Аудио: {d.AudioReports} отдельных записей, число underrun/glitch неизвестно. Не прибавляется к кадровым событиям; источник и причина неизвестны.");
        if (d.AudioEvidence is { } audioEvidence)
        {
            lines.Add($"В сохранённых аудиозаписях: метка нехватки аудиоданных в буфере (AUDIO_BUFFER_UNDERRUN) {audioEvidence.BufferUnderrunRows}; другие/неизвестные причины срабатывания {audioEvidence.OtherOrUnknownReasonRows}.");
            var labels = audioEvidence.RankOneHypotheses.Select(x => $"{CategoryText(x.Category)}: {x.Count}").ToList();
            if (audioEvidence.UnknownHypothesisRows > 0) labels.Add($"неопределённая метка: {audioEvidence.UnknownHypothesisRows}");
            lines.Add("Гипотезы Stuttometer (ранг 1) только в этих аудиозаписях: " + string.Join("; ", labels) + ". Это метки классификатора, а не измеренный виновный драйвер или связь с кадрами игры.");
        }
        if (d.ObservedDetailSpanSeconds is double span && double.IsFinite(span) && span >= 0)
            lines.Add($"Между крайними известными отметками подробных записей: {Number(span)} с ({d.DetailTimestampsKnown}/{d.DetailCount} записей). Это не длительность сеанса и не кадровая серия.");
        else lines.Add("Интервал между отметками подробных записей неизвестен.");
        return string.Join("\n", lines);
    }

    public static string LocalOverview(StuttometerLocalDetailBreakdown d)
    {
        if (d.Rows.Count == 0) return "Именованных кадровых групп нет. Аудио и записи без имени не относятся автоматически к игре.";
        var lines = new List<string> { "Группировка по имени среди сохранённых подробных записей, не по подтверждённому экземпляру процесса. Это не распределение всей сводки по приложениям. Остальные строки нельзя приписывать игре.", };
        foreach (var row in d.Rows)
            lines.Add($"• {row.SafeName}: {row.FrameLikeCount}; {Gap(row)}.");
        if (d.SuggestedFocus == StuttometerSuggestedFocus.UniqueKnownName && d.Rows.FirstOrDefault(r => r.Ordinal == d.SuggestedOrdinal) is { } suggested)
            lines.Add($"Возможный игровой фокус по известному имени: {suggested.SafeName}. Выберите вручную; это не подтверждает цель замера.");
        else if (d.SuggestedFocus == StuttometerSuggestedFocus.AmbiguousOrIncomplete)
            lines.Add("Однозначного игрового фокуса по имени нет (несколько кандидатов или неполный список). Выберите вручную.");
        else lines.Add("Игровой фокус не установлен. Выберите имя вручную, если знаете, какое нужно изучить.");
        return string.Join("\n", lines);
    }

    public static string Focus(StuttometerLocalProcessRow row) =>
        $"Выбранное имя: {row.SafeName}. {row.FrameLikeCount} подробных срабатываний DXGI, {Gap(row)}.\n"
        + "Метки классификатора среди этих записей (ранг 1, не доказанные причины): " + Labels(row)
        + "\nСравнивайте эпизоды только в этом явно выбранном контексте; FPS и причина не установлены.";

    public static IReadOnlyList<string> SummaryEventCounts(StuttometerReportedBenchmark? benchmark)
    {
        var lines = new List<string>();
        if (benchmark?.AudioGlitchCount is long audio) lines.Add($"Аудиособытия по сводке: {audio} (отдельный счётчик).");
        if (benchmark?.JudderEpisodeCount is long judder) lines.Add($"Эпизоды неровного ритма по сводке: {judder} (отдельный счётчик).");
        return lines;
    }

    public static string NextChecks(StuttometerLocalDetailBreakdown d, long? summaryAudioCount = null)
    {
        var lines = new List<string>();
        if (d.FrameLikeReports > 0)
            lines.Add("Кадровые срабатывания: в Opti откройте «Ускорить» для проверки системных ресурсов без автоматических изменений. Встроенный замер кадров выбранной игры пока недоступен; это не замер FPS. Если Stuttometer уже установлен, можно повторить одинаковую сцену с явно выбранной целью. Устанавливать его для проверки Opti не нужно.");
        if (d.AudioReports > 0 || summaryAudioCount is > 0)
        {
            if (d.AudioReports == 0)
                lines.Add("В сводке есть аудиособытия, но подробных аудиозаписей в этом файле нет. По ним нельзя определить приложение или момент сбоя.");
            lines.Add("Аудио: сравните один и тот же звук на ПК, в записи OBS и в потоке RustDesk, если они используются. Если треск только локально — проверьте устройство вывода и микшер Windows; если только в записи — микшер OBS; если только удалённо — монитор качества RustDesk. Отчёт не устанавливает источник.");
            lines.Add("Даже если игра без звука, аудиособытие может относиться к другой программе: выключенная громкость игры не устанавливает источник. Сохраняйте Spotify, OBS и RustDesk в обычном режиме.");
            lines.Add("После локального анализа в Opti откройте «Драйверы → Звук»: там сведения об обнаруженных установленных пакетах и официальные страницы поддержки при доступности. В параметрах звука Windows проверьте фактическое устройство вывода. Пакеты не подтверждают выбранный выход, маршрут приложения или виновный драйвер. Не отключайте звуковую службу, драйверы, музыку, запись или удалённую работу для этой проверки.");
            if (d.AudioEvidence?.RankOneHypotheses.Any(x => x.Category == StuttometerReportedCategory.DpcIsrSpike && x.Count > 0) == true)
                lines.Add("В части сохранённых аудиозаписей Stuttometer пометил гипотезу DPC/ISR. Сопоставьте время звукового сбоя с отдельным измерением длительностей DPC/ISR; доля CPU в системных опросах сама по себе этого не устанавливает.");
        }
        if (lines.Count == 0) lines.Add("Для повторного замера выберите конкретную цель. По имеющимся записям вывод о кадрах или звуке невозможен.");
        return string.Join("\n", lines);
    }

    /// <summary>Separate static, redacted local HTML; never includes basename, file/path/PID, source text or links.</summary>
    public static string BuildRedactedHtml(StuttometerImportSummary summary, int? selectedOrdinal)
    {
        if (summary.LocalDetails is not { } d || d.DetailCount != summary.DetailCount || d.DetailCount is < 0 or > StuttometerSessionImport.MaximumReports ||
            d.Rows.Count > StuttometerSessionImport.MaximumLocalProcessRows || d.FrameLikeReports < 0 || d.AudioReports < 0 || d.OtherOrUnrecognizedReports < 0 ||
            (long)d.FrameLikeReports + d.AudioReports + d.OtherOrUnrecognizedReports != d.DetailCount ||
            d.UnattributedFrameReports < 0 || d.OmittedFrameReports < 0 || d.Rows.Sum(row => (long)row.FrameLikeCount) + d.UnattributedFrameReports + d.OmittedFrameReports != d.FrameLikeReports)
            throw new InvalidDataException("Invalid imported detail projection.");
        if (d.AudioEvidence is { } a && (d.AudioReports <= 0 || a.BufferUnderrunRows < 0 || a.OtherOrUnknownReasonRows < 0 ||
            (long)a.BufferUnderrunRows + a.OtherOrUnknownReasonRows != d.AudioReports || a.UnknownHypothesisRows < 0 ||
            a.RankOneHypotheses is not { Count: <= StuttometerSessionImport.MaximumClassificationRows } ||
            a.RankOneHypotheses.Any(row => row is null || !Enum.IsDefined(row.Category) || row.Count <= 0 || row.Count > d.AudioReports) ||
            a.RankOneHypotheses.Select(row => row.Category).Distinct().Count() != a.RankOneHypotheses.Count ||
            a.RankOneHypotheses.Sum(row => row.Count) + a.UnknownHypothesisRows != d.AudioReports))
            throw new InvalidDataException("Invalid imported audio projection.");
        int expectedOrdinal = 0;
        foreach (var row in d.Rows)
        {
            if (row.Ordinal != ++expectedOrdinal || row.FrameLikeCount <= 0 || row.KnownGapCount < 0 || row.KnownGapCount > row.FrameLikeCount ||
                row.UnknownHypothesisCount < 0 || row.Hypotheses.Count > StuttometerSessionImport.MaximumClassificationRows ||
                row.Hypotheses.Any(x => !Enum.IsDefined(x.Category) || x.Count < 0 || x.Count > row.FrameLikeCount) ||
                row.Hypotheses.Sum(x => x.Count) + row.UnknownHypothesisCount != row.FrameLikeCount ||
                row.MaxReportedGapMs is double gap && (!double.IsFinite(gap) || gap < 0 || gap > 60_000)) throw new InvalidDataException("Invalid imported detail row.");
        }
        if (!d.Rows.Any(row => row.Ordinal == selectedOrdinal)) selectedOrdinal = null;
        var h = new StringBuilder();
        h.Append("<!doctype html><html lang=\"ru\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'\"><title>Opti — обезличенный отчёт Stuttometer</title><style>body{font:16px/1.5 system-ui,sans-serif;max-width:920px;margin:2rem auto;padding:0 1rem;color:#222;background:#fafafa}h1,h2{line-height:1.2}p{white-space:pre-line}table{border-collapse:collapse;width:100%}td,th{padding:.65rem;text-align:left;border-bottom:1px solid #ccc;vertical-align:top;overflow-wrap:anywhere}caption{text-align:left;font-weight:bold}.focus{background:#e8f0fb}small{color:#444}@media(max-width:540px){td,th{padding:.4rem;font-size:.9rem}}</style></head><body><main><h1>Отчёт Stuttometer</h1><p>Обезличенный локальный обзор импортированных записей. Имена процессов, пути, PID и исходные строки не включены. Процесс N — номер строки этого обзора, не проверенная цель.</p>");
        void Line(string text) => h.Append("<p>").Append(WebUtility.HtmlEncode(text)).Append("</p>");
        Line(summary.ReportedBenchmark?.TargetScope == StuttometerReportScope.NoFixedTarget
            ? "Цель в сводке не закреплена (Monitor-All); это не замер одной игры."
            : "Идентичность цели в отчёте не подтверждена.");
        Line(summary.SummaryCount is long count ? $"Срабатывания по сводке Stuttometer: {count}." : "Число срабатываний по сводке неизвестно.");
        Line($"Подробных записей в файле: {summary.DetailCount}. Сводка и подробные записи могут охватывать разные события. Полноту подробных записей проверить нельзя. FPS неизвестен.");
        foreach (var counter in SummaryEventCounts(summary.ReportedBenchmark)) Line(counter);
        Line("Группировка ниже относится только к сохранённым подробным записям. Это не распределение всей сводки по приложениям.");
        Line(Coverage(d));
        h.Append("<h2>Подробные кадровые срабатывания по обезличенным группам</h2><table><caption>Группы по имени, без имён в HTML</caption><thead><tr><th scope=\"col\">Группа</th><th scope=\"col\">Срабатывания</th><th scope=\"col\">Длительность срабатывания</th><th scope=\"col\">Метки ранга 1 (не причины)</th></tr></thead><tbody>");
        foreach (var row in d.Rows)
        {
            h.Append(row.Ordinal == selectedOrdinal ? "<tr class=\"focus\">" : "<tr>");
            h.Append("<th scope=\"row\">Процесс ").Append(row.Ordinal).Append(row.Ordinal == selectedOrdinal ? " (выбран вручную)" : "").Append("</th><td>").Append(row.FrameLikeCount)
                .Append("</td><td>").Append(WebUtility.HtmlEncode(Gap(row))).Append("</td><td>").Append(WebUtility.HtmlEncode(Labels(row))).Append("</td></tr>");
        }
        if (d.Rows.Count == 0) h.Append("<tr><td colspan=\"4\">Именованные группы отсутствуют.</td></tr>");
        h.Append("</tbody></table><h2>Что можно проверить дальше</h2>");
        Line(NextChecks(d, summary.ReportedBenchmark?.AudioGlitchCount));
        h.Append("</main></body></html>");
        if (h.Length > 128 * 1024) throw new InvalidDataException("Imported report too large.");
        return h.ToString();
    }

}
