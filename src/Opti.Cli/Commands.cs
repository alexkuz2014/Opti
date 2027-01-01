using System.Diagnostics;
using System.Text.Json;
using Opti.Analysis;
using Opti.Analysis.Detectors;
using Opti.Core.Fixes;
using Opti.Core.Json;
using Opti.Core.Network;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.Measure.Capture;
using Opti.Measure.Stats;
using Opti.Workflow;
using Opti.Workflow.Measuring;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.Cli;

internal static class Commands
{
    public static int Help()
    {
        Console.WriteLine($"""
            Opti {AppInfo.Version} — диагностика лагов, точечные исправления и честный замер «до / после».

            Пошагово (рекомендуется):
              run      [--goal <цель>] [--mode game|synthetic|presentmon]   Мастер: анализ → замер «до» → план → применение →
                                                                             (перезагрузка) → замер «после» → сравнение → отчёт
              resume                                                         Продолжить после перезагрузки (запускается автоматически)

            Отдельные шаги:
              analyze  [--out profile.json] [--html report.html] [--dpc 30] [--net]
              plan     --goal <цель> [--profile profile.json]                План и точный список изменений (сухой прогон)
              measure  [--mode game|synthetic|presentmon] [--phase before|after] [--runs 3] [--duration 60] [--warmup 10]
                       [--process game.exe] [--out file.json]                Замер (в текущую сессию или в файл)
              presentmon-evidence <file.csv>                                 Чтение CSV --v2_metrics в JSON, без замера и сравнения
              stutter-import <report.json|report.txt>                                   Краткая сводка Stuttometer, только чтение
              stutter-demo <game|app|pc>                                     Синтетический пример диагностики, не замер
              stutter-trial-demo <improved|unchanged|incomplete|conflict|cancelled>  Пробное изменение только в симуляции
              stutter-events <report.ndjson>                                Краткая сводка событий v3, только чтение
              apply    [--goal <цель>] [--fix ID,ID] [--option ID:key=value] [--yes] [--reboot]
              compare  [before.json after.json] [--html out.html]           Сравнение (сессии или двух файлов)
                       [--require-evidence]                                  Код 3, если нельзя вынести вердикт (отчёт всё равно сохраняется)
              ab       --fix HAGS_AB|TIMER_RES_GLOBAL|BCD_TIMERS_RESET [--mode synthetic] [--variant on|off]
                                                                             A/B-проверка спорной настройки, остаётся лучший вариант
              report   [--session ID] [--out report.html] [--open]          HTML-отчёт
              rollback --fix ID [--session ID] | --session ID | --all       Откат
              history                                                        Сессии и журнал изменений
              verify   [--restore]                                            Что из изменённого Opti сбросилось (Windows, драйверы)
              latency  [--seconds 60]                                        Задержка системы: DPC/ISR + точность таймера
              net      [--target 1.1.1.1] [--no-load]                        Пинг, джиттер, bufferbloat
              version                                                        Версия и проверка обновлений
              doctor                                                         Проверка окружения (права, ETW, утилиты, PresentMon)

            Цели: latency (мин. задержка), smooth (плавность), fps (макс. FPS), stream (стрим/запись), quiet (тихо и холодно).
            Данные: {OptiPaths.DataDir}
            """);
        if (LegacyEtwPolicy.IsBlocked)
        {
            Console.WriteLine(LegacyEtwPolicy.DpcUnavailableReason);
            Console.WriteLine(LegacyEtwPolicy.PresentUnavailableReason);
        }
        return 0;
    }

    // ------------------------------------------------------------------ общие помощники

    internal static UserGoal ParseGoal(string? s, UserGoal def = UserGoal.Smoothness) => (s ?? "").ToLowerInvariant() switch
    {
        "" => def,
        "latency" or "1" => UserGoal.LowLatency,
        "smooth" or "2" => UserGoal.Smoothness,
        "fps" or "3" => UserGoal.MaxFps,
        "stream" or "4" => UserGoal.Streaming,
        "quiet" or "5" => UserGoal.QuietCool,
        var x => throw new ArgumentException($"Неизвестная цель «{x}». Варианты: latency, smooth, fps, stream, quiet."),
    };

    internal static MeasureMode ParseMode(string? s, MeasureMode def) => (s ?? "").ToLowerInvariant() switch
    {
        "" => def,
        "game" => MeasureMode.Game,
        "synthetic" or "bench" => MeasureMode.Synthetic,
        "presentmon" or "pm" => MeasureMode.PresentMon,
        var x => throw new ArgumentException($"Неизвестный режим замера «{x}». Варианты: game, synthetic, presentmon."),
    };

    // Known blocked CLI modes refuse before migration/host setup or prompts. Saved-session modes are checked again at the measurement boundary.
    internal static void PreflightLegacyEtw(Args a)
    {
        if (!LegacyEtwPolicy.IsBlocked) return;
        if (a.Command == "latency") LegacyEtwPolicy.RequireDpcAllowed();
        if ((a.Command is "run" or "measure" or "ab") && a.Has("mode"))
            RequireLegacyMeasureAllowed(ParseMode(a.Get("mode"), MeasureMode.Game));
        if (a.Command == "measure" && !a.Has("mode") && a.Get("out") is not null)
            RequireLegacyMeasureAllowed(MeasureMode.Game);
    }

    private static void RequireLegacyMeasureAllowed(MeasureMode mode)
    {
        if (mode == MeasureMode.Game) LegacyEtwPolicy.RequirePresentAllowed();
        if (mode == MeasureMode.PresentMon) LegacyEtwPolicy.RequirePresentMonAllowed();
    }

    private static void RequireWindows(string what)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException(what + " возможно только в Windows.");
    }

    private static UserGoal AskGoal(Args a, OptiSettings settings)
    {
        if (a.Get("goal") is { } g) return ParseGoal(g);
        Console.WriteLine("\nЦель:\n  1 — минимальная задержка (соревновательные игры)\n  2 — плавность (ровный фреймтайм)\n  3 — максимальный FPS\n  4 — стрим / запись\n  5 — тихо и холодно");
        Console.Write($"Выберите [1–5, Enter — {settings.DefaultGoal.Ru()}]: ");
        return ParseGoal(Console.ReadLine()?.Trim(), settings.DefaultGoal);
    }

    private static MeasureMode AskMode(Args a)
    {
        if (a.Get("mode") is { } m)
        {
            var requested = ParseMode(m, MeasureMode.Game);
            RequireLegacyMeasureAllowed(requested);
            return requested;
        }
        bool bench = OperatingSystem.IsWindows() && SyntheticRunner.Locate() is not null;
        Console.WriteLine("\nКак замерять:\n  1 — в реальной игре (вы запускаете игру, программа пишет кадры)" +
                          (bench ? "\n  2 — синтетический тест Opti (полностью воспроизводимо, без игры)" : "") +
                          (LegacyEtwPolicy.PresentMonUnavailableReason is null ? "\n  3 — через PresentMon (если установлен: + режим вывода и задержка)" : ""));
        if (LegacyEtwPolicy.PresentMonUnavailableReason is { } pmReason) Console.WriteLine(pmReason);
        if (LegacyEtwPolicy.PresentUnavailableReason is { } reason) Console.WriteLine(reason + " Автоматической замены теста не будет.");
        Console.Write(LegacyEtwPolicy.IsBlocked ? "Выберите доступный источник: " : "Выберите [1–3, Enter — 1]: ");
        var selected = Console.ReadLine()?.Trim() switch { "2" when bench => MeasureMode.Synthetic, "3" => MeasureMode.PresentMon, _ => MeasureMode.Game };
        RequireLegacyMeasureAllowed(selected);
        return selected;
    }

    // После перезагрузки resume не получает аргументы исходного запуска. Повторяем только
    // единое записанное задание, в тех же пределах, что и в интерфейсе. По кадрам прогрев не восстановить.
    private static (int Runs, int Duration, int Warmup)? ReplayPlan(MeasureMode mode, IReadOnlyList<MeasurementRun> baseline)
    {
        var source = mode switch
        {
            MeasureMode.Synthetic => "Opti.Bench",
            MeasureMode.Game => "ETW",
            MeasureMode.PresentMon => "PresentMon",
            _ => null,
        };
        if (source is null || baseline.Count is < 1 or > 10 || !BaselineEvidence.CanUse(baseline)
            || baseline.Any(r => !string.Equals(r.Source?.Trim(), source, StringComparison.OrdinalIgnoreCase))
            || Comparer.CheckConditions(baseline, []).Any()) return null;
        var first = baseline[0].Conditions;
        if (first.RequestedDurationSec is not { } d || !double.IsInteger(d) || d < 10 || d > (mode == MeasureMode.Synthetic ? 300 : 600)
            || first.WarmupSec is not { } w || !double.IsInteger(w) || w is < 0 or > 120) return null;
        return (baseline.Count, (int)d, (int)w);
    }

    /// <summary>Серия прогонов с подсказками. Для игры — пауза перед каждым прогоном.</summary>
    internal static async Task<List<MeasurementRun>> MeasureSeries(OptiSettings settings, MeasureMode mode, string labelPrefix, Args a, string? process,
        IReadOnlyList<MeasurementRun>? baseline = null)
    {
        RequireLegacyMeasureAllowed(mode);
        RequireWindows("Замер");
        var runner = MeasureRunnerFactory.Create(mode, settings);
        int runs = a.GetInt("runs", settings.MeasureRuns), duration = a.GetInt("duration", settings.MeasureDurationSec),
            warmup = a.GetInt("warmup", mode == MeasureMode.Synthetic ? 5 : settings.MeasureWarmupSec);
        if (baseline is not null && (!a.Has("runs") || !a.Has("duration") || !a.Has("warmup")))
        {
            if (ReplayPlan(mode, baseline) is { } plan)
            {
                if (!a.Has("runs")) runs = plan.Runs;
                if (!a.Has("duration")) duration = plan.Duration;
                if (!a.Has("warmup")) warmup = plan.Warmup;
            }
            else Output.Color(ConsoleColor.Yellow, "Не удалось подтвердить параметры исходной серии. Для пропущенных аргументов использованы значения по умолчанию. Сопоставимость замеров не гарантирована.\n");
        }
        var list = new List<MeasurementRun>();
        Console.WriteLine($"\n{runner.Name}: {runs} прогона по {duration} с (+{warmup} с прогрева не учитываются).");
        if (mode != MeasureMode.Synthetic)
            Console.WriteLine("Совет: подключите зарядку, закройте лишнее, в игре стойте на одном месте или повторяйте один и тот же отрезок.");
        for (int i = 1; i <= runs; i++)
        {
            if (mode != MeasureMode.Synthetic)
            {
                Console.Write($"\nПрогон {i}/{runs}: переключитесь в игру и нажмите Enter здесь (замер начнётся через 5 с)… ");
                Console.ReadLine();
                await Task.Delay(5000);
            }
            var progress = new Progress<MeasureProgress>(pr =>
            {
                var fps = pr.RecentFrameTimesMs.Count > 10 ? $" · {1000.0 / pr.RecentFrameTimesMs.Average():0} FPS" : "";
                Console.Write($"\r  {(pr.Warmup ? "прогрев" : "запись ")} {pr.ElapsedSec,5:0}/{pr.TotalSec:0} с{(pr.Process is null ? "" : " · " + pr.Process)}{fps}      ");
            });
            try
            {
                var run = await runner.RunAsync(new MeasureRequest($"{labelPrefix} #{i}", duration, warmup, process ?? a.Get("process"),
                    mode == MeasureMode.Synthetic ? "синтетика" : a.Get("scenario") ?? "игра"), progress);
                Console.WriteLine();
                list.Add(run);
                var m = Metrics.ComputeAll(run.FrameTimesMs);
                Console.WriteLine($"  {run.Conditions.ProcessName}: {run.FrameTimesMs.Count} кадров · средний FPS {m[MetricId.AvgFps]:0.#} · 1 % low {m[MetricId.Low1Fps]:0.#} · p99 {m[MetricId.FrameTimeP99]:0.##} мс" +
                                  (run.IndependentFlipShare is { } f ? $" · Independent Flip {f * 100:0} %" : "") +
                                  (run.ThermalThrottled ? "  [троттлинг — прогон ненадёжен]" : ""));
                foreach (var w in run.Warnings) Output.Color(ConsoleColor.DarkYellow, "  ! " + w + "\n");
            }
            catch (InvalidOperationException ex)
            {
                Console.WriteLine();
                Output.Color(ConsoleColor.Red, "  " + ex.Message + "\n");
                if (!Output.Confirm("  Повторить прогон?"))
                {
                    if (BaselineEvidence.MarkIncomplete(list, runs) is { } warning)
                        Output.Color(ConsoleColor.DarkYellow, "  ! " + warning + ".\n");
                    break;
                }
                i--;
            }
        }
        return list;
    }

    private static TuneSession SessionForWork(CliHost host, Args a, bool needAnalysis = true)
    {
        if (a.Get("session") is { } id) return host.Workflow.Store.Load(id) ?? throw new ArgumentException($"Сессия {id} не найдена");
        var open = host.Workflow.Store.LatestOpen();
        if (open is not null && open.Stage < SessionStage.Compared) return open;
        if (!needAnalysis) throw new InvalidOperationException("Нет открытой сессии. Начните с «opti-cli run».");
        var analysis = AnalysisLoader.LoadOrCollect(a);
        return host.Workflow.StartSession(analysis, ParseGoal(a.Get("goal"), host.Settings.DefaultGoal));
    }

    private static void PrintApplyReport(ApplyReport report)
    {
        Output.Header($"Результат применения (сессия {report.SessionId})");
        if (report.RestorePoint is not null) Console.WriteLine($"Точка восстановления: {report.RestorePoint}");
        if (report.RestorePointWarning is not null) Output.Color(ConsoleColor.Yellow, report.RestorePointWarning + "\n");
        foreach (var res in report.Results)
        {
            var color = res.Outcome switch { FixOutcome.Applied => ConsoleColor.Green, FixOutcome.Failed => ConsoleColor.Red, FixOutcome.Unverified => ConsoleColor.Yellow, _ => ConsoleColor.Gray };
            var word = res.Outcome switch { FixOutcome.Applied => "применено", FixOutcome.Failed => "ошибка", FixOutcome.NothingToChange => "новых записей нет", FixOutcome.Unverified => "запись не подтверждена", _ => "пропущено" };
            Output.Color(color, $"  {res.FixId}: {word}");
            Console.WriteLine(res.Error is null ? "" : " — " + res.Error);
            foreach (var c in res.Unverified) Output.Color(ConsoleColor.Yellow, $"     не подтверждено повторным чтением: {c.Type} {c.Target}\n");
            foreach (var c in res.Changes) Output.Color(ConsoleColor.DarkGray, $"     {c.Type} {c.Target}: {c.Before} → {c.After}\n");
        }
    }

    private static bool HasUnconfirmedChanges(ApplyReport report) =>
        report.Results.Any(x => x.Outcome is FixOutcome.Failed or FixOutcome.Unverified);

    private static string WriteReport(CliHost host, TuneSession s, CompareOutcome? cmp, string? outPath = null)
    {
        var data = new ReportData
        {
            Session = s,
            Comparison = cmp?.Result ?? (s.Before.Count > 0 && s.After.Count > 0 ? TuneWorkflow.CompareMeasurements(s) : null),
            CompareMessage = cmp?.Message,
            Changes = host.Journal.GetAll().Where(r => TuneWorkflow.OwnsChange(s, r)).ToList(),
            Catalog = host.Workflow.Catalog,
            AppVersion = AppInfo.Version,
        };
        outPath ??= Path.Combine(OptiPaths.ReportsDir, $"report-{s.Id}.html");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        File.WriteAllText(outPath, HtmlReport.Build(data));
        return outPath;
    }

    private static void OpenFile(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { /* нет ассоциации */ }
    }

    private static bool OfferReboot(Args a)
    {
        Output.Color(ConsoleColor.Yellow, "\nДля части изменений нужна перезагрузка. После входа в систему Opti продолжит автоматически.\n");
        if (a.Enabled("reboot") || Output.Confirm("Перезагрузить сейчас?"))
        {
            if (OperatingSystem.IsWindows()) RebootHelper.RestartNow();
            Console.WriteLine("Перезагрузка через 10 секунд…");
            return true;
        }
        Console.WriteLine("Перезагрузитесь, когда будет удобно. Продолжение — «opti-cli resume» (запустится само при входе).");
        return false;
    }

    // ------------------------------------------------------------------ run (мастер)

    public static async Task<int> Run(Args a)
    {
        RequireWindows("Оптимизация");
        using var host = new CliHost();
        var wf = host.Workflow;

        var open = wf.Store.LatestOpen();
        if (open is not null && open.Stage is SessionStage.AwaitingReboot or SessionStage.Applied or SessionStage.VerifiedAfterReboot or SessionStage.MeasuredAfter)
        {
            Console.WriteLine($"Есть незавершённая сессия {open.Id} ({open.Stage}). Продолжаю её.");
            return await ContinueSession(host, open, a);
        }

        var goal = AskGoal(a, host.Settings);
        var analysis = AnalysisLoader.LoadOrCollect(a);
        Output.PrintFindings(analysis.Findings);
        // In the guarded build a refused source must not start a new optimization session.
        MeasureMode? checkedMode = LegacyEtwPolicy.IsBlocked ? AskMode(a) : null;
        var s = wf.StartSession(analysis, goal);
        s.MeasureMode = checkedMode ?? AskMode(a);
        wf.Store.Save(s);

        Output.Header("Шаг 1. Замер «ДО»");
        if (Output.Confirm("Сделать замер «до»? (без него программа не сможет честно показать результат)"))
        {
            var recorded = await MeasureSeries(host.Settings, s.MeasureMode, "до", a, s.GameProcess);
            wf.RecordBefore(s, recorded);
            if (!BaselineEvidence.CanUse(s.Before))
            {
                Console.WriteLine("Исходный замер непригоден. Настройки не изменены.");
                Console.WriteLine($"Отчёт: {WriteReport(host, s, null)}");
                wf.Close(s);
                return 3;
            }
        }
        else
        {
            s.SkipMeasure = true;
            wf.Store.Save(s);
        }
        s.GameProcess = s.Before.FirstOrDefault()?.Conditions.ProcessName is { } pn && s.MeasureMode != MeasureMode.Synthetic ? pn : s.GameProcess;

        Output.Header("Шаг 2. Стратегия");
        var plan = wf.BuildPlan(s);
        Output.PrintPlan(plan, AutoFixPolicy.IsUnattended);
        var chosen = plan.Fixes.Where(AutoFixPolicy.IsUnattended).Select(p => p.Fix).ToList();
        var abCandidates = plan.Fixes.Where(p => p.ApplySeparately).Select(p => p.Fix.Id).ToList();
        if (chosen.Count == 0)
        {
            Console.WriteLine("\nАвтоматически применять нечего. Советы — в отчёте.");
            Console.WriteLine($"Отчёт: {WriteReport(host, s, null)}");
            wf.Close(s);
            return 0;
        }
        Console.WriteLine("\nБудут применены: " + string.Join(", ", chosen.Select(f => f.Id)));
        if (abCandidates.Count > 0) Console.WriteLine("Спорные настройки проверяются отдельно: " + string.Join(", ", abCandidates.Select(id => $"opti-cli ab --fix {id}")));
        if (!a.Enabled("yes") && !Output.Confirm("Применить? Перед изменениями Opti пытается создать точку восстановления, всё записывается в журнал для отката.")) return 1;

        Output.Header("Шаг 3. Применение");
        var report = wf.Apply(s, chosen, CliHost.ExePath, "resume");
        PrintApplyReport(report);
        bool incomplete = HasUnconfirmedChanges(report);
        if (report.RebootRequired) { OfferReboot(a); return incomplete ? 3 : 0; }
        if (incomplete)
        {
            Console.WriteLine("Автоцикл остановлен: результат части изменений не подтверждён. Проверьте отчёт и журнал.");
            Console.WriteLine($"Отчёт: {WriteReport(host, s, null)}");
            return 3;
        }
        return await ContinueSession(host, s, a);
    }

    /// <summary>Продолжение сессии: самопроверка → замер «после» → сравнение → отчёт → решение.</summary>
    private static async Task<int> ContinueSession(CliHost host, TuneSession s, Args a)
    {
        var wf = host.Workflow;
        if (s.Stage == SessionStage.AwaitingReboot)
        {
            int notesBeforeResume = s.Notes.Count;
            var check = wf.ResumeIfRebooted(s);
            if (check is null)
            {
                if (s.ResumeSuppressedByRollback) return PauseForRollbackReview();
                Console.WriteLine("Сессия ждёт перезагрузки. Если Opti не откроется после входа, запустите его вручную.");
                return 0;
            }
            PrintPostReboot(check);
            if (TuneWorkflow.ResumeWarningSince(s, notesBeforeResume) is { } warning)
                Output.Color(ConsoleColor.Yellow, warning + Environment.NewLine);
            if (s.ResumeSuppressedByRollback) return PauseForRollbackReview();
            if (check.SuggestRollback && Output.Confirm("После изменений были сбои системы. Откатить изменения этой сессии?"))
            {
                var rollback = wf.RollbackSession(s);
                PrintRollback(rollback);
                if (rollback.RequiresReview) return 3;
                wf.Close(s);
                return 0;
            }
        }

        if (s.ResumeSuppressedByRollback) return PauseForRollbackReview();

        if (s.PostReboot is { Healthy: false })
        {
            Console.WriteLine("Самопроверка выявила проблему. Автоматический замер не запущен.");
            Console.WriteLine($"Отчёт: {WriteReport(host, s, null)}");
            return 3;
        }
        if (s.SkipMeasure || s.PostReboot is { Healthy: true, Verified: 0 }
            || (s.Stage == SessionStage.Applied && s.AppliedFixIds.Count == 0))
        {
            Console.WriteLine($"Проверяемых изменений или замера не требуется. Отчёт: {WriteReport(host, s, null)}");
            wf.Close(s);
            return 0;
        }
        if (s.Stage is SessionStage.Applied or SessionStage.VerifiedAfterReboot && s.Before.Count > 0)
        {
            if (!BaselineEvidence.CanUse(s.Before))
            {
                Console.WriteLine("Сохранённый исходный замер непригоден. Автоматический замер «после» не запущен.");
                Console.WriteLine($"Отчёт: {WriteReport(host, s, null)}");
                return 3;
            }
            RequireLegacyMeasureAllowed(s.MeasureMode);
            Output.Header("Шаг 4. Замер «ПОСЛЕ» — повторите прежние условия");
            var recorded = await MeasureSeries(host.Settings, s.MeasureMode, "после", a, s.GameProcess, s.Before);
            if (recorded.Count == 0)
            {
                Console.WriteLine("Нет прогонов «после». Замер «до» сохранён. Повторите замер «после»: opti-cli resume.");
                return 3;
            }
            wf.RecordAfter(s, recorded);
        }
        if (s.Before.Count == 0 || s.After.Count == 0)
        {
            Console.WriteLine($"Замера «до» нет — сравнение невозможно. Отчёт: {WriteReport(host, s, null)}");
            wf.Close(s);
            return 0;
        }

        Output.Header("Шаг 5. Сравнение");
        var cmp = wf.Compare(s);
        PrintComparison(cmp.Result);
        Console.WriteLine("\n" + cmp.Message);
        var path = WriteReport(host, s, cmp);
        Console.WriteLine($"Отчёт: {path}");
        if (cmp.Recommendation == Recommendation.SuggestRollback && (a.Enabled("yes") || Output.Confirm("Откатить изменения этой сессии?")))
        {
            var rollback = wf.RollbackSession(s);
            PrintRollback(rollback);
            WriteReport(host, s, cmp, path);
            if (rollback.RequiresReview)
            {
                Console.WriteLine("Откат подтверждён не полностью. Сессия оставлена в истории для проверки.");
                return 3;
            }
        }
        wf.Close(s);
        if (!a.Enabled("no-open")) OpenFile(path);
        return 0;
    }

    private static void PrintPostReboot(PostRebootReport check)
    {
        Output.Header("Самопроверка после перезагрузки");
        Console.WriteLine($"  Подтверждено изменений: {check.Verified}");
        foreach (var n in check.NotApplied) Output.Color(ConsoleColor.Yellow, "  Не применилось: " + n + "\n");
        foreach (var e in check.ReadErrors) Output.Color(ConsoleColor.DarkGray, "  " + e + "\n");
        foreach (var c in check.Crashes) Output.Color(ConsoleColor.Red, $"  Сбой системы {c.Time.LocalDateTime:dd.MM HH:mm}: событие {c.EventId} {c.Source}\n");
        if (check.Healthy && check.Verified > 0) Output.Color(ConsoleColor.Green, "  Проверенные изменения на месте, сбоев не зарегистрировано.\n");
        else if (check.Healthy) Console.WriteLine("  Нет активных записей для проверки.");
    }

    private static void PrintComparison(ComparisonResult result)
    {
        foreach (var m in result.Metrics)
        {
            var color = m.Verdict switch { Verdict.Better => ConsoleColor.Green, Verdict.Worse => ConsoleColor.Red, _ => ConsoleColor.Gray };
            Output.Color(color, "  " + m.Format() + "\n");
            Output.Color(ConsoleColor.DarkGray, $"     95 % ДИ: до [{m.BeforeCi.Low:0.##}; {m.BeforeCi.High:0.##}], после [{m.AfterCi.Low:0.##}; {m.AfterCi.High:0.##}], разброс прогонов {m.RunSpread:0.##}\n");
        }
        foreach (var w in result.Warnings) Output.Color(ConsoleColor.Yellow, "  ! " + w + "\n");
    }

    private static void PrintRollback(RollbackReport rep)
    {
        foreach (var r in rep.Restored) Output.Color(ConsoleColor.Green, $"  восстановлено {r.Type} {r.Target} = {rep.RestoredValues.GetValueOrDefault(r.Id, r.Before)}\n");
        foreach (var r in rep.SkippedChangedExternally) Output.Color(ConsoleColor.Yellow, $"  оставлено {r.Type} {r.Target}: текущее значение не совпало с записью Opti\n");
        foreach (var r in rep.SkippedSupersededBy) Output.Color(ConsoleColor.Yellow, $"  оставлено {r.Type} {r.Target}: позже изменено другим исправлением\n");
        foreach (var e in rep.Errors) Output.Color(ConsoleColor.Red, $"  ошибка: {e}\n");
        if (rep.Restored.Count + rep.SkippedChangedExternally.Count + rep.SkippedSupersededBy.Count + rep.Errors.Count == 0) Console.WriteLine("  Нечего откатывать.");
        if (rep.Restored.Any(r => r.Type is ChangeType.Bcd) || rep.Restored.Any(r => r.Target.Contains("GraphicsDrivers") || r.Target.Contains("Dwm") || r.Target.Contains("kernel")))
            Output.Color(ConsoleColor.Yellow, "  Часть возвращённых настроек вступит в силу после перезагрузки.\n");
    }

    // ------------------------------------------------------------------ resume

    public static async Task<int> Resume(Args a)
    {
        RequireWindows("Продолжение");
        using var host = new CliHost();
        var wf = host.Workflow;
        var s = wf.Store.LatestOpen();
        if (s is null) { Console.WriteLine("Нет незавершённых сессий."); try { new WindowsResumeScheduler().Cancel(); } catch { } return 0; }
        Console.WriteLine($"Opti {AppInfo.Version}: продолжаю сессию {s.Id} (цель: {s.Goal.Ru()}).");

        int rc;
        if (s.AbTests.Any(x => x.Phase == AbPhase.AwaitRebootB))
            rc = await ContinueAb(host, s, a);
        else
            rc = await ContinueSession(host, s, a);

        if (!a.Enabled("yes")) { Console.Write("\nНажмите Enter, чтобы закрыть окно…"); Console.ReadLine(); }
        return rc;
    }

    // ------------------------------------------------------------------ ab

    public static async Task<int> Ab(Args a)
    {
        RequireWindows("A/B-проверка");
        var fixId = a.Get("fix") ?? throw new ArgumentException("Укажите --fix (например, HAGS_AB).");
        using var host = new CliHost();
        var wf = host.Workflow;
        var s = SessionForWork(host, a);
        var mode = ParseMode(a.Get("mode"), SyntheticRunner.Locate() is not null ? MeasureMode.Synthetic : MeasureMode.Game);
        RequireLegacyMeasureAllowed(mode);
        s.MeasureMode = mode;
        var ab = wf.StartAb(s, fixId, a.Get("variant"));
        Output.Header($"A/B: {ab.VariantB}");
        Console.WriteLine("Вариант A — текущее состояние, вариант B — с изменением. Останется тот, что достоверно лучше; при равенстве — исходный.");

        Output.Header("Замер варианта A");
        wf.RecordAbA(s, await MeasureSeries(host.Settings, s.MeasureMode, "A", a, s.GameProcess));
        Output.Header("Применение варианта B");
        var rep = wf.ApplyAbB(s, CliHost.ExePath);
        PrintApplyReport(rep);
        if (rep.RebootRequired) { OfferReboot(a); return 0; }
        return await ContinueAb(host, s, a);
    }

    private static int PauseForRollbackReview()
    {
        Console.WriteLine("Автоматическое сравнение приостановлено после запроса на откат. Проверьте историю Opti перед новым замером.");
        return 3;
    }

    private static async Task<int> ContinueAb(CliHost host, TuneSession s, Args a)
    {
        if (s.ResumeSuppressedByRollback) return PauseForRollbackReview();
        RequireLegacyMeasureAllowed(s.MeasureMode); // Do not advance an unfinished A/B into an unavailable capture.
        var wf = host.Workflow;
        int notesBeforeResume = s.Notes.Count;
        if (s.AbTests.Any(x => x.Phase == AbPhase.AwaitRebootB) && !wf.ResumeAbIfRebooted(s))
        {
            Console.WriteLine("A/B-проверка ждёт перезагрузки.");
            return 0;
        }
        if (TuneWorkflow.ResumeWarningSince(s, notesBeforeResume) is { } warning)
            Output.Color(ConsoleColor.Yellow, warning + Environment.NewLine);
        Output.Header("Замер варианта B");
        var current = wf.CurrentAb(s);
        var runs = await MeasureSeries(host.Settings, s.MeasureMode, "B", a, s.GameProcess,
            current is { Phase: AbPhase.MeasureB, RunsA.Count: >= 2 } ? current.RunsA : []);
        var (ab, result, rb) = wf.DecideAb(s, runs);
        PrintComparison(result);
        Output.Color(ab.KeptB ? ConsoleColor.Green : ConsoleColor.Yellow, "\n" + ab.Summary + "\n");
        if (rb is not null) PrintRollback(rb);
        Console.WriteLine($"Отчёт: {WriteReport(host, s, null)}");
        return rb?.RequiresReview == true ? 3 : 0;
    }

    // ------------------------------------------------------------------ analyze / plan

    public static int Analyze(Args a)
    {
        var result = AnalysisLoader.LoadOrCollect(a);
        if (a.Has("dpc") && LegacyEtwPolicy.DpcUnavailableReason is { } dpcReason)
        {
            // Preserve the ordinary analysis but never present an older DPC value as a fresh recording.
            result.Profile.Dpc = null;
            result.Profile.CollectorErrors.Add("Дополнительная запись DPC/ISR: " + dpcReason);
            Console.WriteLine(dpcReason);
        }
        else if (a.Get("dpc") is { } dpc && OperatingSystem.IsWindows())
        {
            Console.WriteLine($"Тест DPC/ISR {dpc} с — не нагружайте компьютер…");
            result.Profile.Dpc = null;
            try
            {
                result.Profile.Dpc = EtwDpcCapture.Run(TimeSpan.FromSeconds(int.Parse(dpc)));
            }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException
                or TimeoutException or UnauthorizedAccessException)
            {
                result.Profile.CollectorErrors.Add("Дополнительная запись DPC/ISR: " + ex.Message);
            }
        }
        if (a.Enabled("net"))
        {
            Console.WriteLine("Тест сети: пинг в простое и до 200 МБ полезного трафика под нагрузкой…");
            try
            {
                result.Profile.NetQuality = NetworkTest.RunAsync(OptiSettings.Load().NetworkTarget).GetAwaiter().GetResult();
                if (result.Profile.NetQuality.LoadedPingMs is null)
                    Console.WriteLine("Нагрузочный замер: нет данных. " + NetworkLoadExplanation(result.Profile.NetQuality));
            }
            catch (Exception ex) when (ex is InvalidOperationException or
                System.Net.NetworkInformation.PingException or System.Net.Http.HttpRequestException)
            {
                result.Profile.CollectorErrors.Add("Дополнительный тест сети: " + ex.Message);
            }
        }
        if (a.Has("dpc") || a.Enabled("net"))
            result = new AnalysisResult
            {
                Profile = result.Profile,
                Findings = SystemAnalyzer.FromProfile(result.Profile).Findings,
                Timings = result.Timings,
            };

        PrintProfileSummary(result.Profile);
        Output.PrintFindings(result.Findings);
        if (result.Profile.CollectorErrors.Count > 0)
        {
            Output.Header("Не удалось собрать");
            foreach (var e in result.Profile.CollectorErrors) Output.Color(ConsoleColor.DarkGray, "  " + e + "\n");
        }

        var outPath = a.Get("out") ?? Path.Combine(OptiPaths.ReportsDir, $"analysis-{DateTime.Now:yyyyMMdd-HHmmss}.json");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        File.WriteAllText(outPath, OptiJson.Serialize(new { profile = result.Profile, findings = result.Findings, timings = result.Timings }));
        Console.WriteLine($"\nПрофиль и находки: {outPath}");
        if (a.Get("html") is { } html)
        {
            File.WriteAllText(html, HtmlReport.Build(new ReportData
            {
                Session = new TuneSession { Profile = result.Profile, Findings = result.Findings, Goal = OptiSettings.Load().DefaultGoal },
                Catalog = FixCatalog.All(), AppVersion = AppInfo.Version,
            }));
            Console.WriteLine($"HTML-отчёт: {html}");
        }
        return 0;
    }

    private static void PrintProfileSummary(SystemProfile p)
    {
        Output.Header("Профиль ПК");
        Console.WriteLine($"  {DeviceClassification.From(p).Describe()}");
        Console.WriteLine($"  {p.Device.Manufacturer} {p.Device.Model}");
        Console.WriteLine($"  {p.Os.ProductName} {p.Os.DisplayVersion} (сборка {p.Os.Build}.{p.Os.Ubr}){(p.Os.ModifiedBuild is { } m ? $", модифицированная: {m}" : "")}");
        Console.WriteLine($"  CPU: {p.Cpu.Name} — {p.Cpu.TopologyText}");
        foreach (var g in p.Gpus)
            Console.WriteLine($"  GPU: {g.Name} ({(g.IsIntegrated ? "встроенная" : "дискретная")}, драйвер {g.DriverVersion} от {g.DriverDate:yyyy-MM-dd})");
        foreach (var d in p.Displays)
            Console.WriteLine($"  Экран: {d.FriendlyName ?? d.DeviceName} {(d.Width > 0 && d.Height > 0 ? $"{d.Width}×{d.Height} @ " : "")}{DisplayRefreshEvidence.HzText(d.CurrentHz)} (макс. в списке режимов с той же глубиной: {DisplayRefreshEvidence.CompatibleMaximumText(d)}){(d.IsInternal == true ? ", встроенный" : "")}");
        var memory = p.Memory.TotalMb > 0 ? $"{p.Memory.TotalMb / 1024.0:0.#} ГБ" : "объём неизвестен";
        var available = p.Memory.AvailablePercent is { } percent ? $"{percent:0.#} %" : "нет данных";
        Console.WriteLine($"  ОЗУ: {memory}, свободно: {available}, модулей {p.Memory.Modules.Count}");
        if (p.SystemDisk is { } sd) Console.WriteLine($"  Системный диск: {sd.Model} ({sd.MediaType}), {VolumeSpace.SystemText(p)}");
        Console.WriteLine($"  Питание: {(p.Power.OnAcPower == true ? "от сети" : p.Power.OnAcPower == false ? "от батареи" : "?")}, схема {p.Power.ActiveSchemeName ?? p.Power.ActiveSchemeGuid}");
        Console.WriteLine($"  Игр найдено: {p.Games.Count}");
    }

    public static int Plan(Args a)
    {
        var r = AnalysisLoader.LoadOrCollect(a);
        var settings = OptiSettings.Load();
        var wf = new TuneWorkflow(settings, new SessionStore(Path.Combine(Path.GetTempPath(), "opti-plan")), InMemoryBackend.CreateRegistry(out _), new InMemoryChangeJournal());
        var session = new TuneSession { Profile = r.Profile, Findings = r.Findings, Goal = ParseGoal(a.Get("goal"), settings.DefaultGoal) };
        var plan = wf.BuildPlan(session);
        Output.PrintPlan(plan, AutoFixPolicy.IsUnattended);
        if (r.Profile.Displays is { Count: > 0 } displays && displays.Any(d => d?.HasLocalCompatibleRefreshObservation != true))
            Console.WriteLine("Экран: перед сменой частоты заново проверьте текущий режим в Opti. " +
                (a.Get("profile") is not null ? "Сохранённый профиль не подтверждает текущую совместимость." : "Совместимые режимы не подтверждены текущей проверкой."));

        // Some real backends capture backup files on read. Preview from the profile only.
        var backends = ProfileSeeder.CreateEmulation(r.Profile, out _);
        var preview = new ApplyService(backends, new InMemoryChangeJournal(), restore: null)
            .Apply(r.Profile, plan.Fixes.Where(AutoFixPolicy.IsUnattended).Select(f => f.Fix), plan.Goal);
        Output.Header("Что будет изменено (эмуляция на профиле, без записи настроек)");
        foreach (var res in preview.Results)
        {
            var status = res.Outcome switch
            {
                FixOutcome.Applied => "предусмотрено изменение",
                FixOutcome.NothingToChange => "новая запись не предусмотрена",
                FixOutcome.Skipped => "пропущено",
                _ => "не удалось предсказать результат",
            };
            Console.WriteLine($"  {res.FixId}: {status}{(res.Error is null ? "" : " — " + res.Error)}");
            foreach (var c in res.Changes) Output.Color(ConsoleColor.DarkGray, $"     {c.Type} {c.Target}: {c.Before} → {c.After}\n");
        }
        return 0;
    }

    // ------------------------------------------------------------------ measure / apply / compare

    public static async Task<int> Measure(Args a)
    {
        RequireWindows("Замер");
        var settings = OptiSettings.Load();
        var mode = ParseMode(a.Get("mode"), MeasureMode.Game);
        if (a.Get("out") is { } outPath)
        {
            var runs = await MeasureSeries(settings, mode, Path.GetFileNameWithoutExtension(outPath), a, null);
            if (runs.Count == 0)
            {
                Console.WriteLine("Нет записанных прогонов. Файл результата не изменён. Повторите замер.");
                return 3;
            }
            File.WriteAllText(outPath, OptiJson.Serialize(runs));
            Console.WriteLine($"\nЗамер сохранён: {outPath}");
            return 0;
        }
        using var host = new CliHost();
        var s = SessionForWork(host, a);
        var requestedMode = a.Has("mode") ? mode : s.MeasureMode;
        bool after = a.Get("phase") is { } ph ? ph.Equals("after", StringComparison.OrdinalIgnoreCase) : s.Stage >= SessionStage.Applied;
        var series = await MeasureSeries(settings, requestedMode, after ? "после" : "до", a, s.GameProcess);
        if (series.Count == 0)
        {
            Console.WriteLine("Нет записанных прогонов. Этап сессии не изменён. Повторите замер.");
            return 3;
        }
        s.MeasureMode = requestedMode;
        if (after) host.Workflow.RecordAfter(s, series); else host.Workflow.RecordBefore(s, series);
        Console.WriteLine($"\nЗаписано в сессию {s.Id} как «{(after ? "после" : "до")}».");
        return 0;
    }

    public static int Apply(Args a)
    {
        RequireWindows("Применение исправлений");
        using var host = new CliHost();
        var wf = host.Workflow;
        var s = SessionForWork(host, a);
        if (s.BrainReviewOnly)
            throw new InvalidOperationException("Сохранённый пакет Brain требует новой проверки в Opti; выполните новый ручной анализ.");
        if (a.Get("goal") is { } g) s.Goal = ParseGoal(g);
        var plan = wf.BuildPlan(s);
        var requested = a.Get("fix")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var chosen = plan.Fixes.Where(p => requested is null ? AutoFixPolicy.IsUnattended(p) : requested.Contains(p.Fix.Id)).ToList();
        if (requested is not null)
            foreach (var id in requested.Where(id => chosen.All(c => !c.Fix.Id.Equals(id, StringComparison.OrdinalIgnoreCase))))
                Output.Color(ConsoleColor.Yellow, $"{id}: не входит в план для этого ПК и цели — пропущено.\n");
        var separate = chosen.Where(c => c.ApplySeparately).ToList();
        if (separate.Count > 0 && chosen.Count > 1)
        {
            Output.Color(ConsoleColor.Yellow, "Спорные настройки проверяются отдельно: " + string.Join(", ", separate.Select(x => $"opti-cli ab --fix {x.Fix.Id}")) + "\n");
            chosen = chosen.Except(separate).ToList();
        }
        Output.PrintPlan(plan, chosen.Contains);
        if (chosen.Count == 0) { Console.WriteLine("Нечего применять."); return 0; }

        var options = ParseOptions(a);
        if (chosen.Any(choice => choice.Fix.Id == FixIds.StartupDisable))
        {
            options.TryGetValue(FixIds.StartupDisable, out var freshStartup);
            var names = StartupCommandSelection.FromRequest(s.Profile?.Background.StartupItems ?? [],
                freshStartup?.GetValueOrDefault("items"));
            options[FixIds.StartupDisable] = new(StringComparer.OrdinalIgnoreCase) { ["items"] = string.Join('\n', names) };
            Console.WriteLine("Отключить выбранные пункты автозагрузки:");
            foreach (var name in names) Console.WriteLine("  • " + name);
        }
        // A saved session may contain an older group selection. Do not treat it as a new CLI review.
        foreach (var choice in chosen)
        {
            if (choice.Fix is not RegistryDefaultsFixBase registry) continue;
            if (!options.TryGetValue(registry.Id, out var freshRules) || s.Profile is not { } reviewProfile)
                throw new ArgumentException("Укажите новые конкретные правила: --option FIX_ID:rules=RULE_ID,RULE_ID");
            foreach (var rule in registry.ReviewSelection(reviewProfile, freshRules))
                Console.WriteLine($"  • {rule.Id}: {reviewProfile.RegistryAudit[rule.Id]} → {rule.DefaultText}");
        }
        foreach (var (fix, opts) in options) s.FixOptions[fix] = opts;
        Console.WriteLine("\nБудут применены: " + string.Join(", ", chosen.Select(c => c.Fix.Id)));
        if (!a.Enabled("yes") && !Output.Confirm("Продолжить? Перед изменениями Opti попытается создать точку восстановления.")) return 1;

        var report = wf.Apply(s, chosen.Select(c => c.Fix).ToList(), CliHost.ExePath, "resume");
        PrintApplyReport(report);
        Console.WriteLine($"Откат этой сессии: opti-cli rollback --session {s.Id}");
        if (report.RebootRequired) OfferReboot(a);
        else Console.WriteLine("Дальше: «opti-cli measure» (замер «после»), затем «opti-cli compare».");
        return HasUnconfirmedChanges(report) ? 3 : 0;
    }

    private static Dictionary<string, Dictionary<string, string>> ParseOptions(Args a)
    {
        var map = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var o in a.GetAll("option"))
        {
            int c = o.IndexOf(':'), e = o.IndexOf('=');
            if (c <= 0 || e <= c) throw new ArgumentException($"Неверная опция «{o}». Формат: FIX_ID:ключ=значение");
            var fix = o[..c];
            if (!map.TryGetValue(fix, out var d)) map[fix] = d = new(StringComparer.OrdinalIgnoreCase);
            var key = o[(c + 1)..e];
            if (fix.Equals(FixIds.StartupDisable, StringComparison.OrdinalIgnoreCase)
                && key.Equals("items", StringComparison.OrdinalIgnoreCase) && d.ContainsKey(key))
                throw new ArgumentException("Укажите один список пунктов автозагрузки через точку с запятой.");
            if ((fix.Equals(FixIds.RegistryPerfDefaults, StringComparison.OrdinalIgnoreCase) ||
                 fix.Equals(FixIds.RegistrySecurityDefaults, StringComparison.OrdinalIgnoreCase)) &&
                key.Equals(RegistryDefaultsFixBase.RulesOption, StringComparison.OrdinalIgnoreCase) && d.ContainsKey(key))
                throw new ArgumentException("Укажите один новый список конкретных правил реестра.");
            d[key] = o[(e + 1)..].Replace(';', '\n');
        }
        return map;
    }

    public static int PresentMonEvidence(string[] argv)
    {
        if (argv.Length != 2 || argv[1].StartsWith("--", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("Использование: opti-cli presentmon-evidence <file.csv>");
            return 2;
        }

        PresentMonV2Evidence evidence;
        try
        {
            static bool Unc(string p) => p.StartsWith(@"\\", StringComparison.Ordinal)
                || p.StartsWith("//", StringComparison.Ordinal);
            if (Unc(argv[1]) || argv[1].Contains("://", StringComparison.Ordinal))
                throw new InvalidDataException("Выберите локальный CSV, не сетевой путь или URL.");
            var path = Path.GetFullPath(argv[1]);
            if (Unc(path) || (OperatingSystem.IsWindows() && Path.GetPathRoot(path) is { } root
                && new DriveInfo(root).DriveType == DriveType.Network))
                throw new InvalidDataException("Выберите локальный CSV, не сетевой путь.");

            using var input = File.OpenRead(path);
            if (input.Length > PresentMonV2Csv.MaxFileBytes)
                throw new InvalidDataException("CSV больше 32 МиБ. Выберите более короткую запись.");
            using var reader = new StreamReader(input);
            evidence = PresentMonV2Csv.Parse(reader);
        }
        catch (InvalidDataException ex)
        {
            Console.Error.WriteLine("Ошибка: " + ex.Message);
            return 2;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Console.Error.WriteLine("Ошибка: не удалось прочитать локальный CSV.");
            return 2;
        }

        Console.WriteLine(OptiJson.Serialize(evidence));
        return 0;
    }

    public static int Compare(Args a)
    {
        if (a.Positional.Count >= 2)
        {
            var before = ReadComparisonRuns(a.Positional[0]);
            var after = ReadComparisonRuns(a.Positional[1]);
            var result = new Comparer().Compare(before, after);
            Output.Header("Сравнение «до / после»");
            PrintComparison(result);
            Console.WriteLine($"\nИтог: {result.Overall switch { Verdict.Better => "стало лучше", Verdict.Worse => "стало хуже", Verdict.NoChange => "без изменений (в пределах шума)", _ => "недостаточно данных" }}");
            if (a.Get("csv") is { } csv) WriteCsv(csv, before, after);
            if (a.Get("html") is { } html)
            {
                var s = new TuneSession { Before = before, After = after };
                File.WriteAllText(html, HtmlReport.Build(new ReportData { Session = s, Comparison = result, AppVersion = AppInfo.Version }));
                Console.WriteLine($"HTML-отчёт: {html}");
            }
            return CompareExit(a, result);
        }
        RequireWindows("Сравнение сессии");
        using var host = new CliHost();
        var session = SessionForWork(host, a, needAnalysis: false);
        var cmp = host.Workflow.Compare(session);
        Output.Header("Сравнение «до / после»");
        PrintComparison(cmp.Result);
        Console.WriteLine("\n" + cmp.Message);
        var path = WriteReport(host, session, cmp, a.Get("html"));
        Console.WriteLine($"Отчёт: {path}");
        if (a.Get("csv") is { } csv2) WriteCsv(csv2, session.Before, session.After);
        if (cmp.Recommendation == Recommendation.SuggestRollback && Output.Confirm("Откатить изменения этой сессии?"))
        {
            var rollback = host.Workflow.RollbackSession(session);
            PrintRollback(rollback);
            WriteReport(host, session, cmp, path);
            if (rollback.RequiresReview) return 3;
        }
        return CompareExit(a, cmp.Result);
    }

    private static List<MeasurementRun> ReadComparisonRuns(string path)
    {
        try { return OptiJson.Deserialize<List<MeasurementRun>>(File.ReadAllText(path)); }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Сравнение принимает JSON-массив замеров Opti. CSV и JSON presentmon-evidence для сравнения не подходят.", ex);
        }
    }

    private static int CompareExit(Args a, ComparisonResult result) =>
        a.Enabled("require-evidence") && (!result.Reliable || result.Overall == Verdict.Insufficient) ? 3 : 0;

    private static void WriteCsv(string path, IReadOnlyList<MeasurementRun> before, IReadOnlyList<MeasurementRun> after)
    {
        using var w = new StreamWriter(path);
        w.WriteLine("set,run,frame,frametime_ms");
        foreach (var (set, runs) in new[] { ("before", before), ("after", after) })
            for (int r = 0; r < runs.Count; r++)
                for (int f = 0; f < runs[r].FrameTimesMs.Count; f++)
                    w.WriteLine(FormattableString.Invariant($"{set},{r + 1},{f},{runs[r].FrameTimesMs[f]:R}"));
        Console.WriteLine($"Сырые фреймтаймы: {path}");
    }

    // ------------------------------------------------------------------ report / rollback / history

    public static int Report(Args a)
    {
        RequireWindows("Отчёт по сессии");
        using var host = new CliHost();
        var s = a.Get("session") is { } id ? host.Workflow.Store.Load(id) ?? throw new ArgumentException($"Сессия {id} не найдена")
                                           : host.Workflow.Store.All().FirstOrDefault() ?? throw new InvalidOperationException("Сессий ещё нет.");
        var path = WriteReport(host, s, null, a.Get("out"));
        Console.WriteLine($"Отчёт: {path}");
        if (a.Enabled("open")) OpenFile(path);
        return 0;
    }

    /// <summary>Сверяет журнал с наблюдаемым состоянием; --restore применяет только разрешённые и подтверждённые изменения.</summary>
    public static int Verify(Args a)
    {
        RequireWindows("Проверка настроек");
        using var host = new CliHost();
        var svc = new DriftService(WindowsBackends.Create(), host.Journal);
        IReadOnlyList<DriftItem> drift;
        try { drift = svc.Check(); }
        catch (Exception ex) { throw new InvalidOperationException("Не удалось прочитать журнал для проверки настроек.", ex); }
        var unknown = svc.UnreadableCount;
        var powerReview = svc.PowerPolicyReviewCount;
        var obsReview = svc.ObsCompatibilityReviewCount;
        var bcdReview = svc.BcdReviewCount;
        var mpoReview = svc.MpoReviewCount;
        var baselineReview = svc.BaselineReviewCount;
        var appGpuReview = svc.AppGpuReviewCount;
        var menuDelayReview = svc.MenuDelayReviewCount;
        var minimizeReview = svc.MinimizeReviewCount;
        var taskViewReview = svc.TaskViewReviewCount;
        var quickAccessReview = svc.QuickAccessReviewCount;
        var fullPathReview = svc.ExplorerFullPathReviewCount;
        var shortcutReview = svc.AccessibilityHotkeysReviewCount;
        var manual = powerReview + obsReview + bcdReview + mpoReview + baselineReview + appGpuReview + menuDelayReview + minimizeReview + taskViewReview + quickAccessReview + fullPathReview + shortcutReview;
        if (powerReview > 0) Output.Color(ConsoleColor.Yellow,
            $"Ручная проверка политики питания: {powerReview}. Общая команда её не восстановит.\n");
        if (obsReview > 0) Output.Color(ConsoleColor.Yellow,
            $"Ручная проверка совместимости OBS: {obsReview}. Opti не переписывает флаги общей командой.\n");
        if (bcdReview > 0) Output.Color(ConsoleColor.Yellow,
            $"Ручная проверка параметров загрузки (BCD): {bcdReview}. Общая команда их не меняет.\n");
        if (mpoReview > 0) Output.Color(ConsoleColor.Yellow,
            $"Ручная проверка графического параметра MPO: {mpoReview}. Общая команда его не меняет.\n");
        if (baselineReview > 0) Output.Color(ConsoleColor.Yellow,
            $"Отличаются настройки реестра или файла подкачки: {baselineReview}. Общая команда сохраняет текущие значения.\n");
        if (appGpuReview > 0) Output.Color(ConsoleColor.Yellow,
            $"Ручная проверка выбора GPU для приложений: {appGpuReview}. Общая команда не переписывает настройки приложений.\n");
        if (menuDelayReview > 0) Output.Color(ConsoleColor.Yellow,
            $"Ручная проверка задержки меню Windows: {menuDelayReview}. Общая команда её не меняет.\n");
        if (minimizeReview > 0) Output.Color(ConsoleColor.Yellow,
            $"Ручная проверка анимации сворачивания: {minimizeReview}. Общая команда её не меняет.\n");
        if (taskViewReview > 0) Output.Color(ConsoleColor.Yellow,
            $"Ручная проверка кнопки представления задач: {taskViewReview}. Общая команда её настройку не меняет.\n");
        if (quickAccessReview > 0) Output.Color(ConsoleColor.Yellow,
            $"Ручная проверка настроек быстрого доступа Проводника: {quickAccessReview}. Общая команда их не меняет.\n");
        if (fullPathReview > 0) Output.Color(ConsoleColor.Yellow,
            $"Ручная проверка показа полного пути Проводника: {fullPathReview}. При демонстрации экрана имена папок могут быть видны. Общая команда не включает показ.\n");
        if (shortcutReview > 0) Output.Color(ConsoleColor.Yellow,
            $"Ручная проверка горячих клавиш специальных возможностей: {shortcutReview}. Общая команда их не меняет.\n");
        if (unknown > 0) Output.Color(ConsoleColor.Yellow, $"Не удалось проверить настроек: {unknown}.\n");
        if (drift.Count == 0)
        {
            Console.WriteLine(manual == 0 ? "Среди проверенных настроек подтверждённых отклонений нет."
                : "Нет подтверждённых отклонений для общего восстановления.");
            return unknown == 0 && manual == 0 ? 0 : 3;
        }
        Output.Color(ConsoleColor.Yellow, $"Подтверждённых отклонений: {drift.Count}.\n");
        foreach (var d in drift)
            Console.WriteLine($"  {FixIds.Title(d.Record.FixId)} ({d.Record.Target}): стояло {d.Record.After}, сейчас {d.Current}");
        if (!a.Enabled("restore"))
        {
            Console.WriteLine("Вернуть подтверждённые отклонения: opti-cli verify --restore");
            return unknown == 0 && manual == 0 ? 1 : 3;
        }
        var receipt = svc.RestoreWithResult(drift);
        if (receipt.Restored > 0) Console.WriteLine($"Подтверждено восстановление настроек: {receipt.Restored}.");
        if (receipt.AlreadyMatched > 0) Console.WriteLine($"При проверке совпало без записи: {receipt.AlreadyMatched}.");
        if (receipt.Unconfirmed > 0) Console.WriteLine($"Не подтверждено: {receipt.Unconfirmed}.");
        return receipt.Unconfirmed == 0 && unknown == 0 && manual == 0 ? 0 : 3;
    }

    public static int Rollback(Args a)
    {
        RequireWindows("Откат");
        using var host = new CliHost();
        var workflow = host.Workflow;
        ChangeRecord[] Active(Func<ChangeRecord, bool> predicate) => host.Journal.GetAll()
            .Where(record => !record.RolledBack && predicate(record)).ToArray();
        RollbackReport rep;
        if (a.Get("fix") is { } fix)
        {
            var explicitSessionId = a.Get("session");
            rep = explicitSessionId is not null && workflow.Store.Load(explicitSessionId) is { } explicitSession
                ? workflow.RollbackFix(explicitSession, fix)
                : workflow.RollbackJournal(Active(record => record.FixId.Equals(fix, StringComparison.OrdinalIgnoreCase)
                    && (explicitSessionId is null || record.SessionId.Equals(explicitSessionId, StringComparison.Ordinal))));
        }
        else if (a.Get("session") is { } sessionId)
        {
            rep = workflow.Store.Load(sessionId) is { } knownSession
                ? workflow.RollbackSession(knownSession)
                : workflow.RollbackJournal(Active(record => record.SessionId.Equals(sessionId, StringComparison.Ordinal)));
        }
        else if (a.Enabled("all"))
        {
            var approved = Active(_ => true);
            if (!a.Enabled("yes") && !Output.Confirm("Откатить ВСЕ выбранные изменения Opti?")) return 1;
            rep = workflow.RollbackJournal(approved);
        }
        else throw new ArgumentException("Укажите --fix ID, --session ID или --all");
        PrintRollback(rep);
        return rep.RequiresReview ? 3 : 0;
    }

    public static int History(Args a)
    {
        RequireWindows("История");
        using var host = new CliHost();
        var all = host.Journal.GetAll();
        var sessions = host.Workflow.Store.All();
        if (sessions.Count == 0 && all.Count == 0) { Console.WriteLine("Истории пока нет."); return 0; }
        foreach (var s in sessions)
        {
            var saved = JournalHistorySummary.From(s, all);
            Output.Header($"{s.CreatedAt.LocalDateTime:yyyy-MM-dd HH:mm} · {s.Id} · {s.Goal.Ru()} · {saved.Status} · {s.Stage}");
            foreach (var r in saved.Entries)
                Console.WriteLine($"  {(r.RolledBack ? "↩" : "✓")} {r.FixId} {r.Type} {r.Target}: {r.Previous ?? r.Before} → {r.After}");
            foreach (var ab in s.AbTests) Console.WriteLine($"  A/B {ab.FixId}: {ab.Summary ?? ab.Phase.ToString()}");
        }
        var orphan = all.Where(r => sessions.All(s => !TuneWorkflow.OwnsChange(s, r))).ToList();
        if (orphan.Count > 0)
        {
            Output.Header("Изменения вне сессий");
            foreach (var r in orphan) Console.WriteLine($"  {(r.RolledBack ? "↩" : "✓")} {r.SessionId} {r.FixId} {r.Type} {r.Target}: {r.Previous ?? r.Before} → {r.After}");
        }
        return 0;
    }

    // ------------------------------------------------------------------ latency / net / version

    public static int Latency(Args a)
    {
        LegacyEtwPolicy.RequireDpcAllowed();
        RequireWindows("Тест DPC/ISR");
        int seconds = a.GetInt("seconds", 60);
        Console.WriteLine($"Тест задержки системы, {seconds} с. Не запускайте тяжёлые программы.");
        var dpc = EtwDpcCapture.Run(TimeSpan.FromSeconds(seconds));
        var timer = TimerAccuracyTest.Run();
        Output.Header("DPC/ISR — измеренные обработчики");
        Console.WriteLine("Длительность обработчика не измеряет задержку игры и не доказывает её причину.");
        static string Peak(double value) => double.IsFinite(value) && value > 0 ? $"{value:0} мкс" : "нет данных";
        if (dpc.Drivers.Count == 0) Console.WriteLine("В записи нет подходящих событий.");
        foreach (var d in dpc.Drivers.Take(10))
        {
            var high = Math.Max(d.MaxDpcUs, d.MaxIsrUs) > 1000;
            Output.Color(high ? ConsoleColor.Yellow : ConsoleColor.Gray,
                $"  {d.Driver,-28} DPC {Peak(d.MaxDpcUs),12}   ISR {Peak(d.MaxIsrUs),12}\n");
        }
        Output.Header($"Время ожидания в Sleep(1): {timer.Samples} замеров. Это не задержка игры или ввода.");
        Console.WriteLine($"  среднее {timer.MeanMs:0.###} мс, p99 {timer.P99Ms:0.###} мс, максимум {timer.MaxMs:0.###} мс" +
                          (timer.CurrentResolutionMs is { } res ? $", текущее разрешение таймера {res:0.###} мс" : ""));
        Output.PrintFindings(DetectorCatalog.RunAll(new SystemProfile { Dpc = dpc }, new[] { new DpcLatencyDetector() }));
        return 0;
    }

    public static async Task<int> Net(Args a)
    {
        var target = a.Get("target") ?? OptiSettings.Load().NetworkTarget;
        Console.WriteLine($"Пинг до {target} в простое{(a.Enabled("no-load") ? "" : " и под нагрузкой (до 200 МБ полезного трафика)")}…");
        var q = await NetworkTest.RunAsync(target, a.Enabled("no-load") ? null : NetworkTest.DefaultLoadUrl);
        Console.WriteLine($"  В простое: {q.IdlePingMs:0.#} мс, джиттер {q.IdleJitterMs:0.#} мс, потери {q.PacketLossPercent:0.#} %");
        if (q.GatewayPingMs is { } g)
        {
            string jitter = q.GatewayJitterMs is { } j ? $"джиттер {j:0.#} мс" : "джиттер: нет данных";
            string loss = q.GatewayLossPercent is { } p ? $"без ответа {p:0.#} %" : "доля без ответа: нет данных";
            Console.WriteLine($"  До роутера ({q.Gateway}): {g:0.#} мс, {jitter}, {loss}");
        }
        else Console.WriteLine("  Нет данных для оценки участка до роутера.");
        if (q.LoadedPingMs is { } l)
        {
            Console.WriteLine($"  Под нагрузкой: {l:0.#} мс ({l - q.IdlePingMs:+0.#;-0.#;0} мс)");
            Console.WriteLine("  Локальный предпочтительный маршрут ICMP совпал в проверках; путь скачивания и пинг игры не подтверждены.");
        }
        else if (!a.Enabled("no-load"))
            Console.WriteLine("  Под нагрузкой: нет данных. " + NetworkLoadExplanation(q));
        Output.PrintFindings(DetectorCatalog.RunAll(new SystemProfile { NetQuality = q },
            new Opti.Core.Findings.IDetector[] { new NetUnstableDetector(), new NetHighPingDetector(), new BufferbloatDetector() }));
        return 0;
    }

    private static string NetworkLoadExplanation(NetworkQuality q) => IcmpRouteScope.LoadForExactResult(q) switch
    {
        IcmpLoadDisposition.RouteUnavailable => "Локальный маршрут IPv4 не подтверждён; нагрузочный замер не начат или прекращён. Для повтора нужен точный IPv4-адрес.",
        IcmpLoadDisposition.RouteChanged => "Локальный маршрут IPv4 изменился; нагрузочный замер не начат или прекращён.",
        IcmpLoadDisposition.InsufficientReplies => "Недостаточно исходных ответов ICMP; скачивание не начато.",
        _ => "Не удалось подтвердить загрузку во время замера или получить ответы."
    };

    public static async Task<int> Version(Args a)
    {
        Console.WriteLine($"Opti {AppInfo.Version}");
        if (AppInfo.HasUpdateChannel && !a.Enabled("offline") && OptiSettings.Load().CheckForUpdates)
        {
            var u = await UpdateChecker.CheckAsync(AppInfo.Version);
            if (u is null) Console.WriteLine("Не удалось проверить обновления.");
            else if (u.IsNewer) Output.Color(ConsoleColor.Green, $"Доступна версия {u.LatestVersion}: {u.Url}\n");
            else Console.WriteLine("Установлена последняя версия.");
        }
        return 0;
    }
}
