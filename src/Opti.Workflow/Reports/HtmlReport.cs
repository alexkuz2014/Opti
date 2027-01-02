using System.Globalization;
using System.Net;
using System.Text;
using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Measure.Stats;
using Opti.Workflow.Sessions;

namespace Opti.Workflow.Reports;

/// <summary>Данные для отчёта. Всё, кроме сессии, необязательно — отчёт строится из того, что есть.</summary>
public sealed class ReportData
{
    public required TuneSession Session { get; init; }
    public ComparisonResult? Comparison { get; init; }
    public string? CompareMessage { get; init; }
    public AdaptiveFeedbackReport? Adaptive { get; init; }
    /// <summary>Optional exact historical Brain journal projection; not a live Apply or adaptive receipt.</summary>
    public HistoricalActionReport? HistoricalActions { get; init; }
    public IReadOnlyList<ChangeRecord> Changes { get; init; } = Array.Empty<ChangeRecord>();
    public IReadOnlyList<IFix> Catalog { get; init; } = Array.Empty<IFix>();
    public string AppVersion { get; init; } = "";
    /// <summary>Сокращённый HTML с моделями устройств, замерами и числом проблем, без путей и содержимого журнала.
    /// Это не анонимизация устройства. Имя файла и исходную сессию параметр не изменяет.</summary>
    public bool RedactPersonalData { get; init; }
}

/// <summary>Один сокращённый HTML и список включённых полей из того же снимка, без значений.</summary>
public sealed record ShortReportPreview(string Html, string IncludedFields);

/// <summary>Самодостаточный HTML-отчёт (один файл, без внешних ресурсов), светлая и тёмная темы.</summary>
public static class HtmlReport
{
    public static string DiagnosticCardText(Opti.Core.Profile.SystemProfile p, IReadOnlyList<Opti.Core.Findings.Finding> findings, string version) => DiagnosticCard.Build(p, findings, version);

    private static string E(string? s) => WebUtility.HtmlEncode(s ?? "");
    private static string F(double v, string fmt = "0.#") => !double.IsFinite(v) ? "—" : v.ToString(fmt, CultureInfo.GetCultureInfo("ru-RU"));

    public static string Build(ReportData d) => Build(d, d.RedactPersonalData, null);

    public static ShortReportPreview BuildShortPreview(ReportData d)
    {
        var fields = new List<string>();
        var html = Build(d, true, fields);
        return new(html, string.Join("\n", fields.Select(field => "• " + field)));
    }

    private static string Build(ReportData d, bool shortCopy, List<string>? previewFields)
    {
        var s = d.Session;
        var sb = new StringBuilder();
        sb.Append("<!doctype html><html lang=\"ru\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">");
        sb.Append($"<title>Отчёт Opti</title><style>{Css}</style></head><body><main>");

        if (shortCopy) return BuildRedacted(d, sb, previewFields);

        // ---------- Шапка ----------
        var (limit, intervals) = Evidence(d);
        var verdictBadge = s.Outcome switch
        {
            SessionOutcome.Improved when limit is null && d.Comparison?.Overall == Verdict.Better => "<span class=\"badge good\">Стало лучше</span>",
            SessionOutcome.Worse when limit is null && d.Comparison?.Overall == Verdict.Worse => "<span class=\"badge bad\">Стало хуже</span>",
            SessionOutcome.NoEffect when limit is null && d.Comparison?.Overall == Verdict.NoChange => "<span class=\"badge neutral\">Без изменений</span>",
            SessionOutcome.RolledBack when d.Changes.Count != 0 && d.Changes.All(c => c.RolledBack) => "<span class=\"badge neutral\">Записи сняты с учёта</span>",
            _ => "",
        };
        sb.Append("<header><div><h1>Отчёт Opti</h1>");
        if (s.Profile is { } profile)
        {
            var model = $"{profile.Device.Manufacturer} {profile.Device.Model}".Trim();
            var kind = profile.DiscreteGpu is not null || profile.IntegratedGpu is not null
                ? DeviceClassification.From(profile).Describe() : "";
            sb.Append($"<p class=\"muted\">{E(string.Join(" · ", new[] { model, kind }.Where(v => v.Length > 0)))}</p>");
        }
        sb.Append($"<p class=\"muted\">Цель: <b>{E(s.Goal.Ru())}</b> · сессия {E(s.Id)} · {s.CreatedAt.LocalDateTime:dd.MM.yyyy HH:mm}</p></div>{verdictBadge}</header>");

        if (d.CompareMessage is not null)
            sb.Append(limit is null ? $"<p class=\"lead\">{E(d.CompareMessage)}</p>"
                : $"<details><summary>Сохранённое сообщение. Вывод не подтверждён</summary><p>{E(d.CompareMessage)}</p></details>");

        // ---------- Сравнение ----------
        AppendEvidence(sb, d, limit, intervals);
        if(d.Adaptive is { } adaptive) AdaptiveFeedbackHtml.Append(sb,adaptive);
        if (d.Comparison is { } cmp && cmp.Metrics.Count > 0)
        {
            sb.Append("<section><h2>Сравнение «до / после»</h2><div class=\"cards\">");
            foreach (var m in cmp.Metrics) AppendMetric(sb, m, m.Metric, limit is null, intervals);
            sb.Append("</div>");
            foreach (var w in cmp.Warnings) sb.Append($"<p class=\"warn\">⚠ {E(w)}</p>");
            sb.Append("</section>");
        }

        // ---------- Графики ----------
        var b = Representative(s.Before.Where(HasFrames).ToList());
        var a = Representative(s.After.Where(HasFrames).ToList());
        if (b is not null || a is not null)
        {
            var series = new List<ChartSeries>();
            if (b is not null) series.Add(new ChartSeries("До: " + b.Label, "--before", b.FrameTimesMs));
            if (a is not null) series.Add(new ChartSeries("После: " + a.Label, "--after", a.FrameTimesMs));
            AppendCharts(sb, series);
        }

        // ---------- Режим вывода и задержки ----------
        AppendModes(sb, s);
        AppendLatency(sb, s);

        // ---------- A/B ----------
        if (s.AbTests.Count > 0)
        {
            sb.Append("<section><h2>A/B-проверка спорных настроек</h2><table><thead><tr><th>Настройка</th><th>Результат</th><th>Средний FPS A → B</th><th>1 % low A → B</th></tr></thead><tbody>");
            foreach (var ab in s.AbTests)
            {
                var (fps, low) = AbMetrics(ab);
                sb.Append($"<tr><td>{E(Title(d, ab.FixId))}</td><td>{Status(ab)}<br>{E(ab.Summary ?? ab.Phase.ToString())}</td><td>{fps}</td><td>{low}</td></tr>");
            }
            sb.Append("</tbody></table></section>");
        }

        // ---------- Изменения ----------
        if (d.Changes.Count > 0)
        {
            sb.Append("<section><h2>Записи об изменениях Opti</h2><table><thead><tr><th>Исправление</th><th>Настройка</th><th>Прежнее значение</th><th>Записанное намерение</th><th>Статус</th></tr></thead><tbody>");
            foreach (var c in d.Changes)
                sb.Append($"<tr><td>{E(Title(d, c.FixId))}</td><td class=\"mono\">{E(c.Type.ToString())} {E(c.Target)}</td><td class=\"mono\">{E((c.Previous ?? c.Before).ToString())}</td><td class=\"mono\">{E(c.After.ToString())}</td><td>{(c.RolledBack ? "снято с учёта" : "ещё в журнале")}</td></tr>");
            sb.Append("</tbody></table>");
            sb.Append("<p class=\"muted small\">Прежние значения сохранены в журнале Opti, а не взяты из стандартных настроек Windows. Запись сама по себе не подтверждает текущее значение. При откате обнаруженные внешние изменения пропускаются.</p>");
            sb.Append($"<p class=\"muted small\">Откат всей сессии: <code>opti-cli rollback --session {E(s.Id)}</code>, одного исправления: <code>opti-cli rollback --fix ID --session {E(s.Id)}</code>, или кнопка «Откатить» в программе.</p></section>");
        }

        if (s.PostReboot is { } pr)
        {
            sb.Append("<section><h2>Самопроверка после перезагрузки</h2>");
            sb.Append($"<p>Подтверждено изменений: <b>{pr.Verified}</b>.</p>");
            foreach (var n in pr.NotApplied) sb.Append($"<p class=\"warn\">Не применилось: {E(n)}</p>");
            foreach (var error in pr.ReadErrors) sb.Append($"<p class=\"warn\">Ошибка проверки: {E(error)}</p>");
            foreach (var c in pr.Crashes) sb.Append($"<p class=\"bad-text\">Сбой системы {c.Time.LocalDateTime:dd.MM HH:mm}: событие {c.EventId} ({E(c.Source)}) {E(c.Description)}</p>");
            sb.Append("</section>");
        }

        sb.Append("<section><h2>Диагностика</h2>");
        AppendCoverage(sb, s);
        if (s.Profile is { } collected)
            foreach (var error in collected.CollectorErrors) sb.Append($"<p class=\"warn\">{E(error)}</p>");
        foreach (var problem in s.FailedFixes.Except(s.Notes)) sb.Append($"<p class=\"warn\">Не подтверждено: {E(problem)}</p>");
        sb.Append("</section>");

        // ---------- Найденные проблемы ----------
        if (s.Findings.Count > 0)
        {
            sb.Append($"<section><h2>Наблюдения и рекомендации ({s.Findings.Count})</h2><p class=\"muted small\">Снимок не устанавливает, кем или зачем были выбраны прежние настройки. Рекомендации сами ничего не меняют.</p>");
            foreach (var f in s.Findings)
            {
                var cls = f.Severity switch { Severity.Critical => "crit", Severity.Important => "imp", _ => "adv" };
                var sev = f.Severity switch { Severity.Critical => "Критично", Severity.Important => "Важно", _ => "Совет" };
                sb.Append($"<details class=\"finding {cls}\"><summary><span class=\"sev\">{sev}</span> {E(f.Title)}");
                if (f.IsHardwareLimitation) sb.Append(" <span class=\"tag\">железо</span>");
                sb.Append($"</summary><p>{E(f.Explanation)}</p>");
                if (f.Evidence.Count > 0) sb.Append("<ul class=\"evidence\">" + string.Concat(f.Evidence.Select(e => $"<li>{E(e)}</li>")) + "</ul>");
                if (f.ManualSteps.Count > 0) sb.Append("<ol>" + string.Concat(f.ManualSteps.Select(e => $"<li>{E(e)}</li>")) + "</ol>");
                foreach (var link in f.Links)
                {
                    if (Uri.TryCreate(link, UriKind.Absolute, out var destination) &&
                        destination.Scheme == Uri.UriSchemeHttps && destination.Host.Length > 0 &&
                        destination.UserInfo.Length == 0)
                    {
                        sb.Append($"<p><a href=\"{E(destination.AbsoluteUri)}\" rel=\"noopener noreferrer\">{E(link)}</a></p>");
                    }
                    else if (!string.IsNullOrWhiteSpace(link))
                    {
                        sb.Append($"<p class=\"muted\">Справочная запись (не ссылка): {E(link)}</p>");
                    }
                }
                sb.Append("</details>");
            }
            sb.Append("</section>");
        }

        if (s.Profile is { } p) AppendProfile(sb, p);

        foreach (var n in s.Notes) sb.Append($"<p class=\"muted\">{E(n)}</p>");
        sb.Append($"<footer>Opti {E(d.AppVersion)} · отчёт создан {DateTime.Now:dd.MM.yyyy HH:mm}</footer>");
        sb.Append("</main></body></html>");
        return sb.ToString();
    }

    /// <summary>
    /// Независимый список разрешённых полей. Не фильтруем готовый HTML: пути и имена
    /// встречаются также в ссылках, заголовках SVG, журнале и произвольном тексте.
    /// </summary>
    private static string BuildRedacted(ReportData d, StringBuilder sb, List<string>? previewFields)
    {
        var s = d.Session;
        sb.Append("<header><div><h1>Отчёт Opti · сокращённая версия</h1>");
        sb.Append("<p class=\"muted\">Скрыты идентификаторы сессии, пути, ссылки, заметки и тексты журнала. Перед передачей проверьте оставшиеся модели устройств и результаты замеров.</p></div></header>");

        if (s.Profile is { } p)
        {
            sb.Append("<section><h2>Профиль ПК</h2><table class=\"kv\"><tbody>");
            var profileFields = previewFields is null ? null : new List<string>();
            void Row(string key, string? value)
            {
                if (string.IsNullOrWhiteSpace(value)) return;
                sb.Append($"<tr><th>{E(key)}</th><td>{E(value)}</td></tr>");
                profileFields?.Add(key);
            }
            Row("Устройство", $"{ShareProfileFields.Model(p.Device.Manufacturer, p.Label)} {ShareProfileFields.Model(p.Device.Model, p.Label)}".Trim());
            if (p.Os.Build > 0) Row("Windows", $"сборка {p.Os.Build}.{p.Os.Ubr}");
            Row("Процессор", ShareProfileFields.Model(p.Cpu.Name, p.Label));
            if (p.Cpu.Cores > 0) Row("Ядра / потоки", $"{p.Cpu.Cores} / {(p.Cpu.Threads > 0 ? p.Cpu.Threads.ToString() : "—")}");
            foreach (var g in p.Gpus) Row(g.IsIntegrated ? "Встроенная графика" : "Видеокарта", ShareProfileFields.Model(g.Name, p.Label));
            foreach (var screen in p.Displays) Row("Экран", DisplayMode(screen));
            if (p.Memory.TotalMb > 0) Row("Память", $"{F(p.Memory.TotalMb / 1024.0)} ГБ");
            sb.Append("</tbody></table></section>");
            if (profileFields is { Count: > 0 })
                previewFields?.Add("Профиль ПК: " + string.Join(", ", profileFields.Distinct()));
        }

        sb.Append("<section><h2>Диагностика</h2>");
        AppendCoverage(sb, s);
        var diagnosticFields = previewFields is null ? null : new List<string> { "полнота и число находок" };
        if (d.Changes.Count > 0)
        {
            sb.Append($"<p>Записей об изменениях: {d.Changes.Count}. Снято с учёта: {d.Changes.Count(c => c.RolledBack)}.</p>");
            diagnosticFields?.Add("число записей журнала и снятых с учёта записей");
        }
        if (s.FailedFixes.Count > 0)
        {
            sb.Append($"<p class=\"warn\">Не подтверждено исправлений: {s.FailedFixes.Count}.</p>");
            diagnosticFields?.Add("число неподтверждённых исправлений");
        }
        if (s.PostReboot is { } pr)
        {
            sb.Append($"<p>После перезагрузки подтверждено: {pr.Verified}, не применилось: {pr.NotApplied.Count}, ошибок проверки: {pr.ReadErrors.Count}, сбоев системы: {pr.Crashes.Count}.</p>");
            diagnosticFields?.Add("счётчики проверки после перезапуска");
        }
        sb.Append("</section>");
        if (diagnosticFields is not null)
            previewFields?.Add("Диагностика: " + string.Join(", ", diagnosticFields));
        if (d.HistoricalActions is { } history && history.Matches(s,d.Changes))
        {
            AppendHistoricalActions(sb,history);
            previewFields?.Add("Сохранённые действия: фиксированные названия, число записей, снятых записей и исторических отметок чтения");
        }

        var (limit, intervals) = Evidence(d);
        int startOfEvidence = sb.Length;
        AppendEvidence(sb, d, limit, intervals);
        if (sb.Length > startOfEvidence) previewFields?.Add("Статус проверки и ограничения выводов");
        if (d.Adaptive is { } adaptive)
        {
            AdaptiveFeedbackHtml.Append(sb,adaptive);
            previewFields?.Add("Повторная проверка: фиксированные виды настроек, значения до/ожидаемое/прочитанное, статус и ограничения эффекта");
        }
        if (d.Comparison is { } cmp && cmp.Metrics.Count > 0)
        {
            sb.Append("<section><h2>Сравнение «до / после»</h2>");
            sb.Append("<div class=\"cards\">");
            var metricFields = previewFields is null ? null : new List<string>();
            foreach (var m in cmp.Metrics)
            {
                // Имена и единицы из входного отчёта могут содержать произвольный текст.
                if (Metrics.All.FirstOrDefault(item => item.Id == m.Metric.Id) is { } def)
                {
                    AppendMetric(sb, m, def, limit is null, intervals);
                    metricFields?.Add(def.Name);
                }
            }
            sb.Append("</div></section>");
            if (metricFields is { Count: > 0 })
                previewFields?.Add("Показатели «до / после»: " + string.Join(", ", metricFields.Distinct()));
        }

        var series = new List<ChartSeries>();
        foreach (var (label, runs, color) in new[] { ("До", s.Before, "--before"), ("После", s.After, "--after") })
        {
            if (runs.Count == 0) continue;
            var sources = runs.Select(r => r.Source switch
            {
                "Opti.Bench" => "Opti.Bench (синтетическая сцена)",
                "ETW" => "ETW",
                "PresentMon" => "PresentMon",
                _ => "источник не указан",
            }).Distinct();
            sb.Append($"<p>{label}: {string.Join(", ", sources)} · прогонов: {runs.Count} · кадров: {runs.Sum(r => (long)r.FrameTimesMs.Count)}.</p>");
            if (Representative(runs.Where(HasFrames).ToList()) is { } plot)
                series.Add(new ChartSeries($"{label} · прогон №{runs.IndexOf(plot) + 1}", color, plot.FrameTimesMs));
        }
        if (s.Before.Count > 0 || s.After.Count > 0)
            previewFields?.Add("Источники, число прогонов и кадров");
        if (series.Count > 0)
        {
            AppendCharts(sb, series);
            previewFields?.Add("Графики фреймтайма");
        }

        if (s.AbTests.Count > 0)
        {
            sb.Append("<section><h2>A/B · наблюдения</h2>");
            previewFields?.Add("A/B: статус, средний FPS и 1 % low");
            for (int i = 0; i < s.AbTests.Count; i++)
            {
                var ab = s.AbTests[i];
                var (fps, low) = AbMetrics(ab);
                sb.Append($"<p>Проверка №{i + 1}: {Status(ab)}. Средний FPS A → B: {fps}. 1 % low A → B: {low}.</p>");
            }
            sb.Append("</section>");
        }
        return sb.Append("</main></body></html>").ToString();
    }

    private static string Hz(int value) => DisplayRefreshEvidence.HzText(value);
    private static string DisplayMode(DisplayInfo d) =>
        (d.Width > 0 && d.Height > 0 ? $"{d.Width}×{d.Height} @ " : "") + Hz(d.CurrentHz);

    // Общая часть двух копий: только фиксированные категории и числа, не тексты ошибок.
    private static void AppendHistoricalActions(StringBuilder sb, HistoricalActionReport history)
    {
        sb.Append("<section><h2>Сохранённые действия и отметки чтения</h2>");
        sb.Append($"<p>Сохранённых записей: {history.TotalRows}. Снято с учёта: {history.RetiredRows}. " +
            $"Отметок чтения при применении: {history.VerifiedAtOriginalWriteRows} из {history.TotalRows}. Без отметки (неизвестно): {history.TotalRows-history.VerifiedAtOriginalWriteRows}.</p>");
        sb.Append("<p class=\"muted\">Это сохранённые факты, а не новая проверка настроек. Отметка чтения относится к моменту применения; отсутствие отметки не доказывает ошибку. Текущее состояние и эффект не проверены.</p>");
        if (history.Actions.Count>0)
        {
            sb.Append("<table><thead><tr><th>Действие</th><th>Записей</th><th>Снято</th><th>Отметок чтения</th><th>Без отметки</th><th>Применение отмечено в сессии</th></tr></thead><tbody>");
            foreach (var row in history.Actions)
                sb.Append($"<tr><th>{E(row.Title)}</th><td>{row.JournalRows}</td><td>{row.RetiredRows}</td><td>{row.VerifiedAtOriginalWriteRows}</td><td>{row.JournalRows-row.VerifiedAtOriginalWriteRows}</td><td>{(row.SavedAppliedClaim?"да":"нет")}</td></tr>");
            sb.Append("</tbody></table><p class=\"muted\">Отметка в сессии без записи журнала — только сохранённое описание, не подтверждение действия.</p>");
        }
        if (history.UnlabelledRows>0 || history.UnlabelledClaims>0)
            sb.Append($"<p>Без распознанных названий: записей {history.UnlabelledRows}, отметок сессии {history.UnlabelledClaims}.</p>");
        sb.Append("</section>");
    }

    private static void AppendCoverage(StringBuilder sb, TuneSession s)
    {
        if (s.Findings.Count > 0)
            sb.Append($"<p>Находок в отчёте: {s.Findings.Count}. Критичных: {s.Findings.Count(f => f.Severity == Severity.Critical)}, важных: {s.Findings.Count(f => f.Severity == Severity.Important)}.</p>");
        if (s.Profile is not { } p)
        {
            sb.Append("<p class=\"warn\">Профиль ПК недоступен. Полноту диагностики оценить нельзя.</p>");
            return;
        }
        var missing = new List<string>();
        if (p.Gpus.Count == 0) missing.Add("видеокарта");
        if (p.Memory.TotalMb <= 0) missing.Add("объём ОЗУ");
        if (p.Displays.Count == 0 || p.Displays.Any(d => !d.CompatibleRefreshMaximumHz.HasValue))
            missing.Add("разрешение или частота экрана");
        if (missing.Count > 0 || p.CollectorErrors.Count > 0)
        {
            sb.Append("<p class=\"warn\">Проверка неполная.");
            if (missing.Count > 0) sb.Append($" Не хватает данных: {string.Join(", ", missing)}.");
            if (p.CollectorErrors.Count > 0) sb.Append($" Сообщений об ошибках сбора: {p.CollectorErrors.Count}.");
            sb.Append("</p>");
        }
        if (s.Findings.Count == 0)
            sb.Append("<p>По доступным данным находок нет. Это не исключает проблем вне проверенных параметров.</p>");
    }

    // Результат мог быть рассчитан до отката, повторного замера или самопроверки.
    // Для сокращённой копии не подставляем сюда ни одну строку из сессии.
    private static (string? Limit, bool Intervals) Evidence(ReportData d)
    {
        var s = d.Session;
        if (s.SkipMeasure) return ("Сессия без замеров.", false);
        if (s.Outcome == SessionOutcome.RolledBack || d.Changes.Any(c => c.SessionId == s.Id && c.RolledBack))
            return ("В истории есть откат. Замеры не описывают текущее состояние.", false);
        if (s.Stage == SessionStage.AwaitingReboot || s.RebootRequired && s.PostReboot is null)
            return ("Проверка после перезагрузки не завершена.", false);
        if (s.PostReboot is { SuggestRollback: true }) return ("После изменений зарегистрированы сбои системы.", false);
        if (s.FailedFixes.Count > 0 || s.PostReboot is { Healthy: false } or { Verified: <= 0 }
            || s.PostReboot?.CheckedAt < s.AppliedAt)
            return ("Не все изменения подтверждены.", false);
        // Запрос сохраняется до обращения к настройкам. Даже активная запись не доказывает,
        // что после него состояние осталось таким же, как во время замера.
        if (s.ResumeSuppressedByRollback)
            return ("Откат запрошен. Проверьте результат в «Истории».", false);
        if (s.Before.Count == 0 && s.After.Count == 0)
            return ("В сессии нет замеров производительности.", false);
        if (d.Comparison is not { Metrics.Count: > 0 } cmp)
            return ("Нет расчёта для сравнения серий.", false);
        if (SeriesLimit(s.Before, s.After) is { } reason) return (reason, false);
        if (cmp.Overall == Verdict.Insufficient || cmp.Warnings.Count > 0)
            return ("Недостаточно надёжных данных.", false);
        if (!Matches(cmp, s))
            return ("Расчёт не соответствует записанным прогонам.", false);
        if (!SameDuration(s.Before, s.After))
            return ("Длительность прогонов различается.", true);
        return (null, true);
    }

    private static string? SeriesLimit(List<MeasurementRun> before, List<MeasurementRun> after)
    {
        if (before.Count < 2 || after.Count < 2)
            return "Нужно не менее двух надёжных прогонов в каждой серии.";
        var all = before.Concat(after).ToArray();
        if (all.Any(r => !r.IsReliable || !double.IsFinite(r.DurationSec)))
            return "Есть прогоны с предупреждениями или неполными данными.";
        if (all.Any(r => r.Source is not ("Opti.Bench" or "PresentMon" or "ETW"))
            || Comparer.CheckConditions(before, after).Any())
            return "Не удалось подтвердить одинаковые условия замера.";
        return null;
    }

    // Интервалы длительности с допуском ±10 % должны пересекаться, как на экране сравнения.
    private static bool SameDuration(List<MeasurementRun> before, List<MeasurementRun> after)
    {
        var seconds = before.Concat(after).Select(r => r.DurationSec).ToArray();
        return seconds.Min() * 1.1 >= seconds.Max() * 0.9;
    }

    private static bool Matches(ComparisonResult cmp, TuneSession s)
    {
        // Сверяем значения по прогонам, не повторяя бутстреп и не меняя сессию.
        var before = s.Before.Select(r => Metrics.ComputeAll(r.FrameTimesMs)).ToArray();
        var after = s.After.Select(r => Metrics.ComputeAll(r.FrameTimesMs)).ToArray();
        static bool Valid(ConfidenceInterval ci) => double.IsFinite(ci.Low) && double.IsFinite(ci.High) && ci.Low <= ci.High;
        return cmp.Metrics.Count == Metrics.All.Count && cmp.Metrics.Select(m => m.Metric.Id).Distinct().Count() == Metrics.All.Count
            && cmp.Metrics.All(m => Enum.IsDefined(m.Metric.Id) && m.Verdict is Verdict.Better or Verdict.NoChange or Verdict.Worse
                && Valid(m.BeforeCi) && Valid(m.AfterCi) && double.IsFinite(m.Before) && double.IsFinite(m.After)
                && m.BeforeRuns.SequenceEqual(before.Select(v => v[m.Metric.Id]))
                && m.AfterRuns.SequenceEqual(after.Select(v => v[m.Metric.Id]))
                && m.Before == m.BeforeRuns.Average() && m.After == m.AfterRuns.Average());
    }

    private static void AppendEvidence(StringBuilder sb, ReportData d, string? limit, bool intervals)
    {
        var s = d.Session;
        if (d.Comparison is null && s.Before.Count == 0 && s.After.Count == 0 && s.AbTests.Count > 0) return;
        if (limit is not null)
        {
            sb.Append($"<p class=\"warn\">Эффект не подтверждён. {E(limit)}");
            if (d.Comparison is not null || s.Before.Count + s.After.Count > 0) sb.Append(" Значения только для справки.");
            if (intervals) sb.Append(" Доверительные интервалы относятся к каждой серии отдельно.");
            if (d.Comparison is { Warnings.Count: > 0 } cmp) sb.Append($" Предупреждений: {cmp.Warnings.Count}.");
            sb.Append("</p>");
        }
        else sb.Append("<p>Сравнение относится только к записанным прогонам. Оно не доказывает причину различий.</p>");
        if (s.Before.Concat(s.After).Any(r => r.Source == "Opti.Bench"))
            sb.Append("<p class=\"muted\">Opti.Bench измеряет синтетическую сцену, а не FPS в игре.</p>");
    }

    private static bool HasFrames(MeasurementRun run) =>
        run.FrameTimesMs.Count > 1 && run.FrameTimesMs.All(ms => double.IsFinite(ms) && ms > 0)
        && run.DurationSec is > 0 and < double.PositiveInfinity;

    private static string Status(AbTestRecord ab) =>
        ab.Phase != AbPhase.Decided ? "не завершена, значения только для справки"
        : ab.Verdict is not (Verdict.Better or Verdict.Worse or Verdict.NoChange) || SeriesLimit(ab.RunsA, ab.RunsB) is not null || !SameDuration(ab.RunsA, ab.RunsB)
            ? "недостаточно данных, значения только для справки" : "завершена";

    private static void AppendProfile(StringBuilder sb, SystemProfile p)
    {
        sb.Append("<section><h2>Профиль ПК</h2><table class=\"kv\"><tbody>");
        void Row(string k, string? v) { if (!string.IsNullOrWhiteSpace(v)) sb.Append($"<tr><th>{E(k)}</th><td>{E(v)}</td></tr>"); }
        Row("Windows", $"{p.Os.ProductName} {p.Os.DisplayVersion}" + (p.Os.Build > 0 ? $" (сборка {p.Os.Build}.{p.Os.Ubr})" : "") + (p.Os.ModifiedBuild is { } mb ? $", {mb}" : ""));
        Row("Процессор", p.Cpu.Name + (p.Cpu.Cores > 0 && p.Cpu.Threads > 0 ? $" — {p.Cpu.Cores} ядер / {p.Cpu.Threads} потоков" : ""));
        foreach (var g in p.Gpus)
            Row(g.IsIntegrated ? "Встроенная графика" : "Видеокарта", g.Name +
                (g.DriverVersion is null ? "" : $", драйвер {g.DriverVersion}") +
                (g.DriverDate is null ? "" : $" от {g.DriverDate:dd.MM.yyyy}"));
        foreach (var disp in p.Displays) Row("Экран", $"{disp.FriendlyName ?? disp.DeviceName}: {DisplayMode(disp)} (макс. в списке режимов с той же глубиной: {DisplayRefreshEvidence.CompatibleMaximumText(disp)})");
        Row("Память", p.Memory.TotalMb > 0 ? $"{F(p.Memory.TotalMb / 1024.0)} ГБ" +
            (p.Memory.Modules.Count > 0 ? $", модулей: {p.Memory.Modules.Count}" : "") : null);
        if (p.SystemDisk is { } sd) Row("Системный диск", $"{sd.Model} ({sd.MediaType}), {VolumeSpace.SystemText(p)}");
        var scheme = p.Power.ActiveSchemeName ?? p.Power.ActiveSchemeGuid;
        Row("Питание", (p.Power.OnAcPower switch { true => "от сети", false => "от батареи", _ => "нет данных" })
            + (scheme is null ? "" : $", схема {scheme}"));
        sb.Append("</tbody></table></section>");
    }

    private static void AppendMetric(StringBuilder sb, MetricComparison m, MetricDef def, bool compare, bool intervals)
    {
        var cls = !compare ? "neutral" : m.Verdict switch { Verdict.Better => "good", Verdict.Worse => "bad", _ => "neutral" };
        var word = m.Verdict switch { Verdict.Better => "лучше, достоверно", Verdict.Worse => "хуже, достоверно", Verdict.NoChange => "в пределах шума", _ => "мало данных" };
        sb.Append($"<div class=\"card {cls}\"><div class=\"label\">{E(def.Name)}</div>");
        sb.Append($"<div class=\"value\">{F(m.Before)} → <b>{F(m.After)}</b> <small>{E(def.Unit)}</small></div>");
        if (compare)
        {
            var delta = m.Before == 0 || !double.IsFinite(m.DeltaPercent) ? ""
                : $"{(m.DeltaPercent >= 0 ? "+" : "")}{F(m.DeltaPercent)} % · ";
            sb.Append($"<div class=\"delta\">{delta}{word}</div>");
        }
        if (!intervals) { sb.Append("</div>"); return; }
        sb.Append($"<div class=\"ci\">95 % ДИ: {F(m.BeforeCi.Low, "0.##")}–{F(m.BeforeCi.High, "0.##")} → {F(m.AfterCi.Low, "0.##")}–{F(m.AfterCi.High, "0.##")}</div></div>");
    }

    private static void AppendCharts(StringBuilder sb, IReadOnlyList<ChartSeries> series)
    {
        var charts = SvgCharts.RenderBoth(series);
        sb.Append("<section><h2>Фреймтайм</h2>");
        sb.Append(Legend(series));
        sb.Append(charts.FrameTime);
        sb.Append("<p class=\"muted small\">Показан прогон, ближайший к медиане по среднему FPS. Пики вверх — это заметные глазу рывки.</p>");
        sb.Append("<h2>Распределение фреймтайма</h2>");
        sb.Append(Legend(series));
        sb.Append(charts.Distribution);
        sb.Append("<p class=\"muted small\">Чем уже и левее «горб», тем ровнее и быстрее кадры.</p></section>");
    }

    private static (string Fps, string Low) AbMetrics(AbTestRecord ab)
    {
        static string Mean(List<MeasurementRun> runs, MetricId id) =>
            runs.Count == 0 || !runs.All(HasFrames) ? "—" : F(runs.Average(r => Metrics.Compute(id, r.FrameTimesMs)));
        string Pair(MetricId id) => $"{Mean(ab.RunsA, id)} → {Mean(ab.RunsB, id)}";
        return (Pair(MetricId.AvgFps), Pair(MetricId.Low1Fps));
    }

    /// <summary>Прогон, ближайший к медиане по среднему FPS (надёжные — в приоритете).</summary>
    public static MeasurementRun? Representative(IReadOnlyList<MeasurementRun> runs)
    {
        var pool = runs.Where(r => r.IsReliable).ToList();
        if (pool.Count == 0) pool = runs.Where(r => r.FrameTimesMs.Count > 0).ToList();
        if (pool.Count == 0) return null;
        var ordered = pool.OrderBy(r => Metrics.Compute(MetricId.AvgFps, r.FrameTimesMs)).ToList();
        return ordered[ordered.Count / 2];
    }

    private static void AppendModes(StringBuilder sb, TuneSession s)
    {
        if (!s.Before.Concat(s.After).Any(r => r.PresentModes is { Count: > 0 })) return;
        var before = Modes(s.Before);
        var after = Modes(s.After);
        static string Coverage(int used, int total) => total == 0 ? "нет прогонов" : $"{used} из {total}";
        sb.Append("<section><h2>Режим вывода кадров</h2>");
        sb.Append($"<p>Прогоны с режимом для каждого кадра: до — {Coverage(before.Used, s.Before.Count)}; после — {Coverage(after.Used, s.After.Count)}.</p>");
        if (before.Used == 0 && after.Used == 0)
            sb.Append("<p class=\"warn\">Для расчёта долей не хватает полных данных о режимах.</p>");
        else if (before.Used < s.Before.Count || after.Used < s.After.Count)
            sb.Append("<p class=\"warn\">При неполных данных доли кадров рассчитаны только по указанным прогонам, не по всей серии.</p>");

        if (before.Used > 0 || after.Used > 0)
        {
            static string Share(Dictionary<string, double> shares, string mode, bool complete)
            {
                if (!shares.TryGetValue(mode, out var value)) return complete && shares.Count > 0 ? "0 %" : "—";
                return value switch
                {
                    < 0.1 => "&lt;0,1 %",
                    > 99.9 and < 100 => "&gt;99,9 %",
                    _ => $"{F(value)} %",
                };
            }
            sb.Append("<table><thead><tr><th>Режим</th><th>До</th><th>После</th></tr></thead><tbody>");
            foreach (var mode in before.Shares.Keys.Union(after.Shares.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
            {
                var b = Share(before.Shares, mode, before.Used == s.Before.Count);
                var a = Share(after.Shares, mode, after.Used == s.After.Count);
                sb.Append($"<tr><td>{E(mode)}</td><td>{b}</td><td>{a}</td></tr>");
            }
            sb.Append("</tbody></table><p class=\"muted small\">Independent Flip и Composed описывают режим вывода кадров. По режиму нельзя определить задержку ввода или причину её изменения.</p>");
        }
        sb.Append("</section>");
    }

    private static (Dictionary<string, double> Shares, int Used) Modes(IReadOnlyList<MeasurementRun> runs)
    {
        // В старых записях счётчики могли включать прогрев или пропускать часть кадров.
        var total = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        int used = 0;
        foreach (var r in runs)
        {
            if (r.PresentModes is not { Count: > 0 } modes || !HasFrames(r)
                || modes.Any(p => p.Value <= 0 || p.Key.Trim().ToUpperInvariant() is "" or "NA" or "N/A" or "UNKNOWN" or "?" or "-")
                || modes.Values.Sum(v => (long)v) != r.FrameTimesMs.Count) continue;
            foreach (var (name, count) in modes)
            {
                var key = name.Trim();
                total[key] = total.GetValueOrDefault(key) + count;
            }
            used++;
        }
        long sum = total.Values.Sum();
        return (total.ToDictionary(kv => kv.Key, kv => kv.Value * 100.0 / sum, StringComparer.OrdinalIgnoreCase), used);
    }

    private static void AppendLatency(StringBuilder sb, TuneSession s)
    {
        static bool FromPresentMon(MeasurementRun run) =>
            string.Equals(run.Source?.Trim(), "PresentMon", StringComparison.OrdinalIgnoreCase);
        static double? FrameStart(MeasurementRun run) =>
            FromPresentMon(run) && run.PresentMonDisplayColumns is { DisplayLatency: true } ? run.AvgFrameStartToDisplayMs : null;
        static double? PresentCall(MeasurementRun run) =>
            FromPresentMon(run) && run.PresentMonDisplayColumns is { MsUntilDisplayed: true } ? run.AvgPresentCallToDisplayMs : null;

        var all = s.Before.Concat(s.After);
        bool pc = all.Any(r => r.AvgPcLatencyMs.HasValue);
        bool frameStart = all.Any(r => FrameStart(r).HasValue);
        bool presentCall = all.Any(r => PresentCall(r).HasValue);
        bool unclassified = all.Any(r => r.AvgDisplayLatencyMs.HasValue);
        if (!pc && !frameStart && !presentCall && !unclassified) return;

        static string Cell(List<MeasurementRun> runs, Func<MeasurementRun, double?> read)
        {
            if (runs.Count == 0) return "—";
            var known = runs.Where(HasFrames).Select(read).Where(ms => ms is > 0 and < double.PositiveInfinity)
                .Select(ms => ms!.Value).ToList();
            double mean = known.Count == runs.Count ? known.Average() : double.NaN;
            var value = !double.IsFinite(mean) ? "—" : mean < 0.01 ? "&lt;0,01 мс" : $"{F(mean, "0.##")} мс";
            return $"{value} ({known.Count} из {runs.Count})";
        }

        sb.Append("<section><h2>Оценки задержки</h2>");
        if (pc || frameStart || presentCall)
        {
            sb.Append("<table><thead><tr><th>Показатель</th><th>До</th><th>После</th></tr></thead><tbody>");
            void Row(string label, Func<MeasurementRun, double?> read) =>
                sb.Append($"<tr><td>{label}</td><td>{Cell(s.Before, read)}</td><td>{Cell(s.After, read)}</td></tr>");
            if (pc) Row("Оценка задержки ПК", r => r.AvgPcLatencyMs);
            if (frameStart) Row("С начала кадра на ЦП до показа", FrameStart);
            if (presentCall) Row("От вызова Present() до показа", PresentCall);
            sb.Append("</tbody></table><p class=\"muted small\">В скобках указано, для скольких прогонов сохранена оценка. Среднее показано, только если она есть во всех прогонах серии. Это отдельные показатели, их нельзя складывать или считать полной задержкой ввода.</p>");
        }
        if (unclassified)
            sb.Append("<p class=\"muted small\">В старых записях точка отсчёта неизвестна. Значения сохранены в данных сессии, но не включены в сравнение.</p>");
        sb.Append("</section>");
    }

    private static string Title(ReportData d, string fixId) =>
        d.Catalog.FirstOrDefault(f => f.Id.Equals(fixId, StringComparison.OrdinalIgnoreCase))?.Title ?? fixId;

    private static string Legend(IEnumerable<ChartSeries> series) =>
        "<div class=\"legend\">" + string.Concat(series.Select(s => $"<span><i style=\"background:var({s.CssColorVar})\"></i>{E(s.Name)}</span>")) + "</div>";

    private const string Css = """
        :root{--bg:#f6f7f9;--panel:#fff;--text:#16181d;--muted:#5d6470;--border:#e2e5ea;--grid:#e8ebef;
          --good:#1a7f4b;--good-bg:#e6f4ec;--bad:#b3261e;--bad-bg:#fbeaea;--neutral-bg:#eef0f3;--warn:#8a5a00;
          --before:#8a94a6;--after:#2f6fde;--crit:#b3261e;--imp:#b26a00;--adv:#5d6470;}
        @media (prefers-color-scheme:dark){:root:not([data-theme="light"]){--bg:#111317;--panel:#1a1d23;--text:#e8eaee;--muted:#9aa2ae;
          --border:#2b3038;--grid:#262a31;--good:#4cc38a;--good-bg:#173226;--bad:#f2766b;--bad-bg:#3a1d1b;--neutral-bg:#23272e;--warn:#f0b54a;
          --before:#7d8696;--after:#5b9bff;--crit:#f2766b;--imp:#f0b54a;--adv:#9aa2ae;}}
        :root[data-theme="dark"]{--bg:#111317;--panel:#1a1d23;--text:#e8eaee;--muted:#9aa2ae;--border:#2b3038;--grid:#262a31;--good:#4cc38a;
          --good-bg:#173226;--bad:#f2766b;--bad-bg:#3a1d1b;--neutral-bg:#23272e;--warn:#f0b54a;--before:#7d8696;--after:#5b9bff;--crit:#f2766b;--imp:#f0b54a;--adv:#9aa2ae;}
        *{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--text);font:15px/1.5 "Segoe UI",system-ui,sans-serif}
        main{max-width:1040px;margin:0 auto;padding:24px 16px 48px}
        header{display:flex;justify-content:space-between;align-items:flex-start;gap:16px;flex-wrap:wrap}
        h1{margin:0 0 4px;font-size:26px}h2{font-size:18px;margin:28px 0 12px}
        section{background:var(--panel);border:1px solid var(--border);border-radius:12px;padding:4px 20px 16px;margin-top:16px;overflow-x:auto}
        .muted{color:var(--muted);margin:2px 0}.small{font-size:13px}.lead{font-size:17px;margin:16px 0 0}
        .badge{padding:6px 14px;border-radius:999px;font-weight:600;white-space:nowrap}
        .good{background:var(--good-bg);color:var(--good)}.bad{background:var(--bad-bg);color:var(--bad)}.neutral{background:var(--neutral-bg);color:var(--muted)}
        .cards{display:grid;grid-template-columns:repeat(auto-fill,minmax(220px,1fr));gap:12px}
        .card{border-radius:10px;padding:12px 14px;border:1px solid var(--border)}.card .label{font-size:13px;opacity:.85}
        .card .value{font-size:20px;margin:4px 0;color:var(--text)}.card .delta{font-weight:600}.card .ci{font-size:12px;color:var(--muted);margin-top:4px}
        .warn{color:var(--warn)}.bad-text{color:var(--bad)}
        .chart{width:100%;height:auto;display:block}.chart .grid{stroke:var(--grid);stroke-width:1}.chart .axis{fill:var(--muted);font-size:11px}
        .legend{display:flex;gap:16px;flex-wrap:wrap;font-size:13px;color:var(--muted);margin-bottom:6px}
        .legend i{display:inline-block;width:12px;height:12px;border-radius:3px;margin-right:6px;vertical-align:-1px}
        table{border-collapse:collapse;width:100%;font-size:14px}th,td{text-align:left;padding:7px 8px;border-bottom:1px solid var(--border);vertical-align:top}
        th{color:var(--muted);font-weight:600}.kv th{width:200px}.mono{font-family:Consolas,ui-monospace,monospace;font-size:12px;word-break:break-all}
        details.finding{border-left:4px solid var(--adv);padding:6px 12px;margin:8px 0;background:var(--neutral-bg);border-radius:6px}
        details.crit{border-color:var(--crit)}details.imp{border-color:var(--imp)}
        summary{cursor:pointer;font-weight:600}.sev{font-size:12px;text-transform:uppercase;letter-spacing:.04em;color:var(--muted);margin-right:6px}
        .crit .sev{color:var(--crit)}.imp .sev{color:var(--imp)}.tag{font-size:11px;padding:1px 8px;border-radius:999px;background:var(--panel);border:1px solid var(--border);color:var(--muted);font-weight:500}
        .evidence{color:var(--muted);font-size:13px}code{font-family:Consolas,ui-monospace,monospace;background:var(--neutral-bg);padding:1px 5px;border-radius:4px}
        footer{margin-top:24px;color:var(--muted);font-size:12px;text-align:center}
        a{color:var(--after)}
        """;
}
