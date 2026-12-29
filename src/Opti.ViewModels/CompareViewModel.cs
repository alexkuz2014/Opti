using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Fixes.Services;
using Opti.Measure.Stats;
using Opti.Workflow;
using Opti.Workflow.Reports;
using Opti.Workflow.Dev;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

public sealed partial class AppliedFixItem : ObservableObject
{
    public required string FixId { get; init; }
    public required string Title { get; init; }
    public required string Changes { get; init; }
    [ObservableProperty] private bool _rolledBack;
    public string StatusText => RolledBack ? "снято с учёта" : "ещё в журнале";
    partial void OnRolledBackChanged(bool value) => OnPropertyChanged(nameof(StatusText));
}

public sealed partial class CompareViewModel : PageViewModel
{
    private readonly TuneSession _session;
    private readonly AbTestRecord? _ab;

    private CompareViewModel(MainViewModel main, TuneSession s, ComparisonResult result, string message, Recommendation rec, AbTestRecord? ab) : base(main)
    {
        _session = s;
        _ab = ab;
        if (s.Maximum && ab is null)
            UniversalSummary = UniversalOptimizationReview.From(s)?.Summary;
        Result = result;
        Recommendation = rec;
        var before = ab is null ? s.Before : ab.RunsA;
        var after = ab is null ? s.After : ab.RunsB;
        var gap = CheckCoverage(before, after);
        NextStep = gap?.Next;
        // Сохранённое решение (в том числе уже выполненный откат) не пересматриваем.
        // Если архив не позволяет проверить условия, статистику показываем как наблюдение.
        Message = gap?.Reason ?? message;
        if (gap is not null)
        {
            if (ab is { KeptB: true }) Message += " Вариант B оставлен, но его преимущество не подтверждено.";
            else if (ab is not null && !HasEvidence && !string.IsNullOrWhiteSpace(ab.Summary)) Message += " " + ab.Summary;
            else if (s.Outcome == SessionOutcome.RolledBack) Message += " Изменения сессии уже отменены.";
            else if (ab is null && s is { Maximum: true, AutoMode: true, Outcome: SessionOutcome.Unknown }
                && result.Overall == Verdict.Worse)
                NextStep = "Полный откат не подтверждён. Сначала проверьте оставшиеся записи в «Истории».";
        }
        if (ShowVerdict && before.Concat(after).Any() &&
            before.Concat(after).All(r => string.Equals(r.Source?.Trim(), "Opti.Bench", StringComparison.OrdinalIgnoreCase)))
            Message = "Только встроенная 3D-сцена: " + Message;
        MessageColor = !ShowVerdict ? Palette.Neutral : result.Overall switch
            { Verdict.Better => Palette.Good, Verdict.Worse => Palette.Bad, _ => Palette.Neutral };
        foreach (var m in result.Metrics)
            if (double.IsFinite(m.Before) || double.IsFinite(m.After)) Cards.Add(new MetricCard(m));
        foreach (var w in result.Warnings) Warnings.Add(w);
        // Число прогонов берём из самого сравнения: при нехватке данных в нём могут
        // остаться справочные значения. Это не число надёжных прогонов.
        var metric = result.Metrics.FirstOrDefault();
        HasCsvFrames = before.Concat(after).Any(r => r.FrameTimesMs.Count > 0);
        (BeforeDetails, BeforeLabel, BeforePlotDetails, BeforeFrames) = DescribeSeries(ab is null ? "До" : "A: " + ab.VariantA, before, metric?.BeforeRuns.Length);
        (AfterDetails, AfterLabel, AfterPlotDetails, AfterFrames) = DescribeSeries(ab is null ? "После" : "B: " + ab.VariantB, after, metric?.AfterRuns.Length);
        MeasuredSummary = metric is null || metric.BeforeRuns.Length == 0 || metric.AfterRuns.Length == 0
            ? "Измерение: для сравнения нужны данные обеих серий."
            : ShowVerdict ? "Измерено: средние значения по прогонам."
            : "Измерено: значения только для справки. По ним нельзя оценить эффект изменений.";
        if (before.Concat(after).Any(r => string.Equals(r.Source?.Trim(), "Opti.Bench", StringComparison.OrdinalIgnoreCase)))
            MeasuredSummary += " Opti.Bench — синтетическая сцена, а не замер в игре.";
        else if (ShowVerdict) MeasuredSummary += " Одинаковый игровой эпизод Opti проверить не может.";
        if (ShowVerdict && before.Concat(after).All(r => r.IndependentFlipShare is >= 0 and <= 1))
            FlipText = $"Independent Flip, среднее по прогонам: {before.Average(r => r.IndependentFlipShare):P0} → {after.Average(r => r.IndependentFlipShare):P0}";
        LoadFixes();
    }

    public static CompareViewModel ForSession(MainViewModel m, TuneSession s, CompareOutcome? outcome = null)
    {
        // Только завершение замера вправе сохранить первое решение. Открытие готового отчёта
        // не возвращает закрытую сессию в работу и не меняет результат выполненного отката.
        if (outcome is null && s.Stage == SessionStage.MeasuredAfter && s.Outcome != SessionOutcome.RolledBack
            && s.Before.Count > 0 && s.After.Count > 0)
            outcome = m.Services.Workflow.Compare(s);
        if (outcome is not null)
        {
            m.QuickMonitor.CaptureReviewedCompare(s, outcome);
            return new CompareViewModel(m, s, outcome.Result, outcome.Message, outcome.Recommendation, null);
        }

        var result = TuneWorkflow.CompareMeasurements(s);
        var (message, recommendation) = result.Overall switch
        {
            Verdict.Better => ("В записанном тесте результат улучшился.", Recommendation.Keep),
            Verdict.Worse => ("В записанном тесте результат ухудшился.", Recommendation.SuggestRollback),
            Verdict.NoChange => ("Разница в пределах шума измерений.", m.Services.Settings.RollbackWhenNoEffect
                ? Recommendation.SuggestRollback : Recommendation.MarkNoEffect),
            _ => ("Нет данных для сравнения.", Recommendation.NeedMoreData),
        };
        return new CompareViewModel(m, s, result, message, recommendation, null);
    }

    public static CompareViewModel ForAb(MainViewModel m, TuneSession s, AbTestRecord ab, ComparisonResult result) =>
        new(m, s, result, ab.Summary ?? "", result.Overall == Verdict.Insufficient ? Recommendation.NeedMoreData
            : ab.KeptB ? Recommendation.Keep : Recommendation.MarkNoEffect, ab);

    public override string Title => _ab is null ? "Сравнение «до / после»" : $"A/B: {_ab.VariantB}";
    public ComparisonResult Result { get; }
    public ObservableCollection<MetricCard> Cards { get; } = new();
    /// <summary>Записанные итоги дополнительных шагов.</summary>
    public ObservableCollection<LogItem> MaxSteps { get; } = new();
    public ObservableCollection<string> Warnings { get; } = new();
    public ObservableCollection<AppliedFixItem> AppliedFixes { get; } = new();
    public IReadOnlyList<double> BeforeFrames { get; }
    public IReadOnlyList<double> AfterFrames { get; }
    public string BeforeLabel { get; }
    public string AfterLabel { get; }
    public string BeforeCaption => IsAb ? "A" : "До";
    public string AfterCaption => IsAb ? "B" : "После";
    public string BeforePlotDetails { get; }
    public string AfterPlotDetails { get; }
    public bool HasCsvFrames { get; }
    public string BeforeDetails { get; }
    public string AfterDetails { get; }
    /// <summary>Статистический результат сценария. Не гарантирует полноту данных старых версий.</summary>
    public bool HasEvidence => Result.Overall != Verdict.Insufficient;
    public bool ShowVerdict => HasEvidence && NextStep is null;
    public string? NextStep { get; }
    public string MetricHeading => ShowVerdict ? "Сравнение показателей" : "Измерения без оценки эффекта";
    public bool HasCharts => BeforeFrames.Count > 1 || AfterFrames.Count > 1;
    public string? FlipText { get; }
    public string Message { get; }
    public string MessageColor { get; }
    public Recommendation Recommendation { get; }
    public bool SuggestRollback => Recommendation == Recommendation.SuggestRollback && _session.Outcome != SessionOutcome.RolledBack;
    public bool ShowRollbackHint => ShowVerdict && SuggestRollback;
    public string RollbackHint => Result.Overall switch
    {
        Verdict.NoChange => "Разница в пределах шума. В настройках включено предложение отката при отсутствии эффекта.",
        Verdict.Worse => "Результат хуже, чем было, — рекомендуется откатить.",
        _ => "",
    };
    public bool IsAb => _ab is not null;

    /// <summary>Две отдельные строки итога: что исправлено в настройках и что измерено. Не смешиваются в один «+N %».</summary>
    public string FixedSummary { get; private set; } = "";
    public string MeasuredSummary { get; }
    public string? UniversalSummary { get; }
    public bool HasUniversalSummary => UniversalSummary is not null;
    private AdaptiveFeedbackReport? CurrentAdaptiveFeedback => !IsAb && ReferenceEquals(Main.Session,_session)
        ? AdaptiveFeedbackReport.Capture(Main.QuickMonitor.AdaptiveRecheckForCurrentOwner()) : null;
    public bool HasAdaptiveFeedback => CurrentAdaptiveFeedback is not null;
    public string? AdaptiveHeadline => CurrentAdaptiveFeedback?.Headline;
    public string? AdaptiveActionText => CurrentAdaptiveFeedback?.ActionText;
    public string? AdaptiveMemoryText => CurrentAdaptiveFeedback?.MemoryText;
    public string? AdaptiveSettingsText => CurrentAdaptiveFeedback?.SettingsText;
    public string? AdaptiveNextStep => CurrentAdaptiveFeedback?.NextStep;

    private (string Reason, string Next)? CheckCoverage(List<MeasurementRun> before, List<MeasurementRun> after)
    {
        var series = IsAb ? "A и B" : "«до» и «после»";
        if (_ab is { Phase: AbPhase.AwaitRebootB })
            return ("Перезагрузка для варианта B не подтверждена.", "Продолжите проверку после перезагрузки или проверьте откат в «Истории». Эти данные не подтверждают эффект.");
        if (!IsAb && (_session.Stage == SessionStage.AwaitingReboot || _session.RebootRequired && _session.PostReboot is null))
            return ("Проверка после перезагрузки не завершена.", "Проверьте состояние сессии на главной или в «Истории». Эти данные не подтверждают эффект.");
        if (!IsAb && _session.PostReboot is { SuggestRollback: true })
            return ("После изменений отмечены сбои системы.", "Сначала проверьте записи в «Истории» и рассмотрите откат. Не повторяйте нагрузочный тест до выяснения причин.");
        if (!IsAb && (_session.FailedFixes.Count > 0 || _session.PostReboot is { Healthy: false } or { Verified: <= 0 }
            || _session.PostReboot?.CheckedAt < _session.AppliedAt))
            return ("Не все изменения подтверждены.", "Откройте «Историю» и проверьте, какие изменения остались. Повторный тест сам по себе не подтвердит применение настроек.");
        if (before.Count == 0 || after.Count == 0)
            return ("Нет двух серий для сравнения.", $"Для следующего сравнения запишите {series}. Нужны хотя бы два полных прогона в каждой серии.");

        var runs = before.Concat(after).ToArray();
        if (runs.Any(r => r.ThermalThrottled))
        {
            // Опрос идёт и при прогреве, а в записи нет времени срабатывания флага.
            var phase = runs.Any(r => r.ThermalThrottled && r.Conditions.WarmupSec is > 0 and < double.PositiveInfinity)
                ? " Сигнал мог появиться ещё при прогреве." : "";
            return ("В записи есть сигнал о тепловом ограничении." + phase + " Его длительность и влияние на кадры неизвестны.",
                "Перед следующим сравнением сделайте паузу и дайте компьютеру остыть.");
        }
        if (runs.Any(r => r.Conditions.OnAcPower != true))
            return ("Не все прогоны подтверждают питание от сети.", "Подключите блок питания и проводите обе серии при одном режиме питания.");
        var sources = runs.Select(r => r.Source?.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (sources.Length != 1 || sources[0]?.ToUpperInvariant() is not ("ETW" or "PRESENTMON" or "OPTI.BENCH"))
            return ("Единый источник кадров не подтверждён.", $"В сериях {series} используйте один способ записи. Не смешивайте тест Opti.Bench, ETW и PresentMon.");
        if (runs.Any(r => r.FrameTimesMs.Count == 0 || r.FrameTimesMs.Any(ms => !double.IsFinite(ms) || ms <= 0)
            || !double.IsFinite(r.DurationSec)))
            return ("В записи есть пустые или повреждённые прогоны.", "Повторите обе серии без прерываний. До завершения прогонов не закрывайте игру или окно теста.");
        // Для одной и той же длительности с допуском ±10 % (как при захвате игры)
        // интервалы всех прогонов должны пересекаться. Пресет и сумма серии не доказывают этого.
        var seconds = runs.Select(r => r.DurationSec).ToArray();
        if (seconds.Min() * 1.1 < seconds.Max() * 0.9)
            return ($"Длительность прогонов различается: от {seconds.Min():0.##} до {seconds.Max():0.##} с.",
                "Задайте одинаковую длительность для обеих серий и записывайте один и тот же отрезок целиком, без пауз и меню.");
        if (before.Count(r => r.IsReliable) < 2 || after.Count(r => r.IsReliable) < 2)
            return ("Не хватает надёжных прогонов.", $"Для {series} запишите минимум по два полных прогона без предупреждений, не менее 300 кадров в каждом.");
        if (!HasEvidence)
            return ("По этим сериям нельзя оценить эффект.", "Сверьте предупреждения. Используйте одну сцену, процесс, экран и режим питания в обеих сериях.");
        return null;
    }

    private static (string Details, string Label, string PlotDetails, IReadOnlyList<double> Frames) DescribeSeries(
        string name, List<MeasurementRun> runs, int? included)
    {
        if (runs.Count == 0) return ($"{name}: нет записей.", "", "", []);
        static string Source(MeasurementRun run)
        {
            string source = string.IsNullOrWhiteSpace(run.Source) ? "источник не записан" : run.Source.Trim();
            string? process = run.Conditions.ProcessName?.Trim();
            return string.IsNullOrEmpty(process) || source.Equals(process, StringComparison.OrdinalIgnoreCase)
                ? source : $"{source} ({process})";
        }

        // Время всей записи без прогрева, а не заданная в настройках длительность
        // и не время одного прогона, который показан на графике.
        var sources = string.Join(", ", runs.Select(Source).Distinct(StringComparer.OrdinalIgnoreCase));
        var valid = runs.Where(r => r.FrameTimesMs.Count > 0 && r.FrameTimesMs.All(ms => double.IsFinite(ms) && ms > 0)
            && double.IsFinite(r.DurationSec)).ToList();
        double seconds = valid.Sum(r => r.DurationSec);
        string duration = valid.Count == runs.Count && double.IsFinite(seconds)
            ? $"{seconds:0.###} с без прогрева" : "длительность неизвестна";
        string count = included is { } n ? $"прогонов в расчёте: {n} из {runs.Count}" : $"прогонов: {runs.Count}";
        var details = $"{name} · {sources} · всего кадров: {runs.Sum(r => (long)r.FrameTimesMs.Count)} · {duration} · {count}";

        var drawable = valid.Where(r => r.FrameTimesMs.Count > 1).ToList();
        var clean = drawable.Where(r => r.IsReliable && r.Warnings.Count == 0).ToList();
        var plot = HtmlReport.Representative(clean.Count > 0 ? clean : drawable);
        if (plot is null) return (details, "", "", []);

        // Подпись относится только к изображённому прогону. Пик берём до ограничения оси и прореживания.
        static string Positive(double value) => value < 0.001 ? "< 0,001" : $"{value:0.###}";
        var plotDetails = $"{Source(plot)} · интервалов: {plot.FrameTimesMs.Count} · {Positive(plot.DurationSec)} с"
            + $" · максимум: {Positive(plot.FrameTimesMs.Max())} мс"
            + (plot.IsReliable ? "" : " · прогон с ограничениями");
        return (details, $"{name} · прогон №{runs.IndexOf(plot) + 1}", plotDetails, plot.FrameTimesMs);
    }

    private void LoadFixes()
    {
        AppliedFixes.Clear();
        MaxSteps.Clear();
        foreach (var st in _session.MaxSteps ?? new()) MaxSteps.Add(MaxRunViewModel.ToItem(st));
        var records = Main.Services.Journal.GetAll().Where(r => TuneWorkflow.OwnsChange(_session, r)).ToList();
        int total = records.Select(r => r.FixId).Distinct().Count();
        foreach (var g in records.GroupBy(r => r.FixId))
        {
            AppliedFixes.Add(new AppliedFixItem
            {
                FixId = g.Key,
                Title = Main.Services.Workflow.Catalog.FirstOrDefault(f => f.Id == g.Key)?.Title ?? Opti.Core.Fixes.FixIds.Title(g.Key),
                Changes = string.Join("\n", g.Select(r => $"{r.Type} {r.Target}: {r.Previous ?? r.Before} → {r.After}")),
                RolledBack = g.All(r => r.RolledBack),
            });
        }
        int active = AppliedFixes.Count(f => !f.RolledBack);
        FixedSummary = total == 0 ? "В журнале этой сессии нет записей об изменениях."
            : $"Настроек в журнале сессии: {total}. Не снято с учёта: {active}.";
        OnPropertyChanged(nameof(FixedSummary));
        RefreshAdaptiveFeedback();
    }

    private bool _rollbackReviewPending;
    private bool IsCurrentRollbackPage() => ReferenceEquals(Main.CurrentPage, this) &&
        (_ab is null || _session.AbTests?.Any(a => ReferenceEquals(a, _ab)) == true);

    [RelayCommand]
    private Task RollbackFixAsync(AppliedFixItem? item) =>
        item is not null && AppliedFixes.Contains(item) && !item.RolledBack
            ? ReviewRollbackAsync(item.FixId)
            : Task.CompletedTask;

    [RelayCommand]
    private Task RollbackSessionAsync() => IsAb ? Task.CompletedTask : ReviewRollbackAsync(null);

    private async Task ReviewRollbackAsync(string? fixId)
    {
        if (_rollbackReviewPending || !IsCurrentRollbackPage()) return;
        _rollbackReviewPending = true;
        var sessionContext = Main.Session; // An open report need not belong to the currently active work session.
        int departed = 0;
        IDisposable? executionHold = null;
        void ObserveContext(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName is nameof(MainViewModel.CurrentPage) or nameof(MainViewModel.Session))
                Interlocked.Exchange(ref departed, 1);
        }
        bool IsCurrent() => Volatile.Read(ref departed) == 0 && IsCurrentRollbackPage() &&
            ReferenceEquals(Main.Session, sessionContext);

        Main.PropertyChanged += ObserveContext;
        try
        {
            string? knownTitle = Main.Services.Workflow.Catalog.FirstOrDefault(f => f.Id == fixId)?.Title;
            string label = fixId is null ? "Откат сессии" :
                knownTitle is null ? "Откат исправления" : $"Откат «{knownTitle}»";
            var result = await Main.Services.Workflow.ReviewCompareRollbackAsync(_session, fixId, async selection =>
            {
                string scope = fixId is null ? "Сессия на экране сравнения" : knownTitle ?? "Выбранное исправление";
                string ab = selection.AbCount == 0 ? "" : $" Из них A/B-записей этой сессии: {selection.AbCount}.";
                var approved = await Main.Services.ConfirmAsync("Подтвердите откат",
                    $"{scope}. Записей журнала для отката: {selection.Count}.{ab}\n\n" +
                    "Если текущее значение отличается от записанного Opti, оно будет пропущено. Продолжить?");
                if (!approved || !IsCurrent()) return false;
                executionHold = Main.HoldForApply();
                return true;
            }, IsCurrent);
#if DEV
            if (result.Status == CompareRollbackStatus.Completed && result.Report is { } completedRollback)
                DevCompletion.Rollback(Main.Services, completedRollback);
#endif

            if (result.Status == CompareRollbackStatus.PausedScopeChanged)
            {
                Main.ShowMessage("Откат не начат. Автоматическое продолжение уже остановлено; проверьте журнал в «Истории».", error: true);
                return;
            }
            if (!IsCurrent() || result.Status == CompareRollbackStatus.Cancelled) return;
            if (result.Status is CompareRollbackStatus.Unavailable or CompareRollbackStatus.ScopeChanged)
            {
                Main.ShowMessage(result.Status == CompareRollbackStatus.Unavailable
                    ? "Откат не начат: не удалось подтвердить, что эти записи можно откатить из сравнения. Проверьте записи в «Истории»."
                    : "Откат не начат: журнал или сессия изменились либо не читаются. Проверьте записи в «Истории».", error: true);
                return;
            }

            if (result.Status == CompareRollbackStatus.Completed && result.Report is { } actualRollback)
                Main.QuickMonitor.CaptureReviewedRollback(_session, actualRollback);
            try { LoadFixes(); }
            catch { Main.ShowMessage("Не удалось обновить журнал. Проверьте итог в «Истории».", error: true); return; }
            if (fixId is null)
            {
                OnPropertyChanged(nameof(SuggestRollback));
                OnPropertyChanged(nameof(ShowRollbackHint));
            }
            ShowRollbackResult(result.Report ?? new RollbackReport(), label);
        }
        catch
        {
            if (IsCurrent()) Main.ShowMessage("Не удалось подтвердить откат. Проверьте журнал в «Истории».", error: true);
        }
        finally
        {
            Main.PropertyChanged -= ObserveContext;
            executionHold?.Dispose();
            _rollbackReviewPending = false;
        }
    }

    private void ShowRollbackResult(RollbackReport report, string scope)
    {
        int restored = report.Restored.Count, superseded = report.SkippedSupersededBy.Count;
        int conflicts = report.SkippedChangedExternally.Count, errors = report.Errors.Count;
        bool incomplete = conflicts > 0 || errors > 0;
        if (!incomplete && restored == 0 && superseded == 0)
        {
            Main.ShowMessage($"{scope}: нет активных записей для отмены.");
            return;
        }

        Main.ShowMessage($"{scope}{(incomplete ? " не завершён" : "")}. Восстановлено настроек: {restored}." +
            (superseded > 0 ? $" Снято старых записей: {superseded}. Более поздние изменения сохранены." : "") +
            (conflicts > 0 ? $" Значение отличается от записанного Opti. Пропущено записей: {conflicts}." : "") +
            (errors > 0 ? $" Ошибок: {errors}." : "") +
            (incomplete ? " Проверьте результат в «Истории»." : ""), error: incomplete);
    }

    private string? _shareCopyPath;
    private TuneSession? _shareCopyContext;
    private bool _sharePreviewPending;
    public string? RevealCopyText => _shareCopyPath is null ? null : $"Показать {Path.GetFileName(_shareCopyPath)} в папке";

    public override void OnShown()
    {
        Main.PropertyChanged -= OnShareRevealContextChanged;
        Main.QuickMonitor.PropertyChanged -= OnAdaptiveFeedbackChanged;
        if (ReferenceEquals(Main.CurrentPage, this))
        {
            Main.PropertyChanged += OnShareRevealContextChanged;
            Main.QuickMonitor.PropertyChanged += OnAdaptiveFeedbackChanged;
        }
        RevealRedactedCopyCommand.NotifyCanExecuteChanged();
        RefreshAdaptiveFeedback();
    }

    private void OnShareRevealContextChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (nameof(MainViewModel.CurrentPage) or nameof(MainViewModel.Session))) return;
        if (!ReferenceEquals(Main.CurrentPage, this))
        {
            Main.PropertyChanged -= OnShareRevealContextChanged;
            Main.QuickMonitor.PropertyChanged -= OnAdaptiveFeedbackChanged;
        }
        RevealRedactedCopyCommand.NotifyCanExecuteChanged();
        RefreshAdaptiveFeedback();
    }

    private void OnAdaptiveFeedbackChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(QuickMonitorViewModel.AdaptiveRecheckText) or nameof(QuickMonitorViewModel.PostActionText))
            RefreshAdaptiveFeedback();
    }

    private void RefreshAdaptiveFeedback()
    {
        OnPropertyChanged(nameof(HasAdaptiveFeedback)); OnPropertyChanged(nameof(AdaptiveHeadline));
        OnPropertyChanged(nameof(AdaptiveActionText)); OnPropertyChanged(nameof(AdaptiveMemoryText));
        OnPropertyChanged(nameof(AdaptiveSettingsText)); OnPropertyChanged(nameof(AdaptiveNextStep));
    }

    private bool CanRevealRedactedCopy() => !_sharePreviewPending && _shareCopyPath is not null
        && ReferenceEquals(Main.CurrentPage, this) && ReferenceEquals(Main.Session, _shareCopyContext);

    private ReportData CreateReportData() => new()
    {
        Session = _session,
        Comparison = _ab is null ? Result : (_session.Before.Count > 0 && _session.After.Count > 0 ? TuneWorkflow.CompareMeasurements(_session) : null),
        CompareMessage = _ab is null ? Message : null,
        Adaptive = CurrentAdaptiveFeedback,
        Changes = Main.Services.Journal.GetAll().Where(r => TuneWorkflow.OwnsChange(_session, r)).ToList(),
        Catalog = Main.Services.Workflow.Catalog,
        AppVersion = Main.Services.AppVersion,
    };

    [RelayCommand]
    private void ExportHtml()
    {
        string path;
        try
        {
            path = FullHtmlReportFile.Save(Main.Services.ReportsDir, FullHtmlReportKind.Comparison, _session.Id, HtmlReport.Build(CreateReportData()));
        }
        catch (Exception)
        {
            Main.ShowMessage("Не удалось сохранить полный HTML. Проверьте доступ к папке отчётов и свободное место.", error: true, issue: DevUiIssueCode.HtmlSaveFailed);
            return;
        }
        LocalReportOpenResult opened;
        try { opened = Main.Services.RequestOpenFullReport(path, FullHtmlReportKind.Comparison, _session.Id); }
        catch (Exception) { opened = LocalReportOpenResult.Failed; }
        if (opened != LocalReportOpenResult.Requested)
            Main.ShowMessage("HTML сохранён, но открыть его не удалось. Файл остаётся в локальной папке отчётов.", error: true, issue: DevUiIssueCode.HtmlOpenFailed);
        else Main.ShowMessage("HTML сохранён. Запрос открытия передан браузеру.");
    }

    [RelayCommand]
    private async Task ExportRedactedHtmlAsync()
    {
        if (_sharePreviewPending || !ReferenceEquals(Main.CurrentPage, this)) return;
        _sharePreviewPending = true;
        var sessionContext = Main.Session;
        bool contextChanged = false, writing = false;
        void ObserveContext(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName is nameof(MainViewModel.CurrentPage) or nameof(MainViewModel.Session))
                contextChanged = true;
        }
        Main.PropertyChanged += ObserveContext;
        try
        {
            RevealRedactedCopyCommand.NotifyCanExecuteChanged();
            var preview = HtmlReport.BuildShortPreview(CreateReportData());
            var message =
                "В сокращённой копии будут эти поля (без показа значений):\n" + preview.IncludedFields +
                "\n\nПути, ссылки, заметки и текст журнала не включены. Модели устройств и замеры могут остаться. Копия не анонимна." +
                "\nСохранить HTML на этом компьютере? Ничего не отправится.";
            if (!await Main.Services.ConfirmAsync("Предпросмотр сокращённой копии", message) ||
                contextChanged || !ReferenceEquals(Main.CurrentPage, this)) return;

            writing = true;
            var path = ReportShareCopy.Save(Main.Services.ReportsDir, preview.Html);
            _shareCopyContext = sessionContext;
            SetProperty(ref _shareCopyPath, path, nameof(RevealCopyText));
            Main.ShowMessage("Копия сохранена на компьютере. Ничего не отправлено.");
        }
        catch (Exception ex)
        {
            if (writing) SetProperty(ref _shareCopyPath, null, nameof(RevealCopyText));
            Main.ShowMessage(writing && (ex is IOException or UnauthorizedAccessException)
                ? "Не удалось записать копию. Проверьте доступ к папке отчётов и свободное место."
                : "Не удалось подготовить сокращённый отчёт.", error: true);
        }
        finally
        {
            Main.PropertyChanged -= ObserveContext;
            _sharePreviewPending = false;
            RevealRedactedCopyCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(CanRevealRedactedCopy))]
    private void RevealRedactedCopy()
    {
        if (!CanRevealRedactedCopy() || _shareCopyPath is not { } path) return;
        if (File.Exists(path)) Main.Services.RevealFile(path);
        else
        {
            SetProperty(ref _shareCopyPath, null, nameof(RevealCopyText));
            RevealRedactedCopyCommand.NotifyCanExecuteChanged();
            Main.ShowMessage("Копия не найдена. Сохраните её ещё раз.", error: true);
        }
    }

    [RelayCommand]
    private void ExportCsv()
    {
        string? path;
        try { path = PublishCsv(); }
        catch (Exception ex)
        {
            Main.ShowMessage(ex is IOException or UnauthorizedAccessException
                ? "Не удалось сохранить CSV. Проверьте доступ к папке отчётов и свободное место."
                : "Не удалось подготовить CSV.", error: true);
            return;
        }
        if (path is null) Main.ShowMessage("Не удалось подобрать свободное имя для CSV в папке отчётов.", error: true);
        else Main.ShowMessage("CSV сохранён: " + path);
    }

    private string? PublishCsv()
    {
        static bool IsName(string? value) => !string.IsNullOrWhiteSpace(value) && value is not ("." or "..")
            && value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !value.Contains('\\') && !value.Contains(':');

        var id = _session.Id;
        var fix = _ab?.FixId;
        if (!IsName(id) || (_ab is not null && !IsName(fix))) throw new InvalidDataException();
        var stem = $"frames-{id}{(fix is null ? "" : "-ab-" + fix)}";
        var folder = Directory.CreateDirectory(Main.Services.ReportsDir);
        if ((folder.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException();
        var temp = Path.Combine(folder.FullName, $".frames-{Guid.NewGuid():N}.tmp");
        var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        bool published = false;
        try
        {
            using (file)
            {
                using (var writer = new StreamWriter(file, leaveOpen: true)) WriteCsv(writer);
                file.Flush(flushToDisk: true);
            }

            // Публикуем только готовый файл. Другое окно может занять имя между проверкой и переносом.
            for (int i = 1; i <= 100; i++)
            {
                var path = Path.Combine(folder.FullName, i == 1 ? $"{stem}.csv" : $"{stem}-{i}.csv");
                if (Path.Exists(path)) continue;
                try
                {
                    File.Move(temp, path);
                    published = true;
                    return path;
                }
                catch (IOException) when (Path.Exists(path)) { }
            }
            return null;
        }
        finally
        {
            if (!published)
            {
                try { File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private void WriteCsv(TextWriter w)
    {
        w.WriteLine("set,run,frame,frametime_ms");
        var sets = _ab is null ? new[] { ("before", _session.Before), ("after", _session.After) } : new[] { ("A", _ab.RunsA), ("B", _ab.RunsB) };
        foreach (var (set, runs) in sets)
            for (int r = 0; r < runs.Count; r++)
                for (int f = 0; f < runs[r].FrameTimesMs.Count; f++)
                    w.WriteLine(FormattableString.Invariant($"{set},{r + 1},{f},{runs[r].FrameTimesMs[f]:R}"));
    }

    [RelayCommand]
    private void Finish()
    {
        if (_rollbackReviewPending) return;
        if (_ab is null) Main.Services.Workflow.Close(_session);
        Main.Session = _session;
        Main.History.Refresh();
        Main.Navigate(Main.History);
    }
}
