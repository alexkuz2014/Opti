using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Core.Fixes;
using Opti.Core.Strategy;
using Opti.Workflow.Maximum;
using Opti.Workflow.Dev;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

public abstract partial class PageViewModel : ObservableObject
{
    protected PageViewModel(MainViewModel main) => Main = main;
    public MainViewModel Main { get; }
    public abstract string Title { get; }
    /// <summary>Вызывается при показе страницы.</summary>
    public virtual void OnShown() { }
}

public sealed partial class NavItem : ObservableObject
{
    public required string Title { get; init; }
    public required string Icon { get; init; }
    public required Func<PageViewModel> Page { get; init; }
    /// <summary>Заголовок группы над пунктом (первый пункт группы).</summary>
    public string? Header { get; init; }
    /// <summary>Пункт внизу панели (История, Настройки).</summary>
    public bool IsFooter { get; init; }
    /// <summary>Подсказка для недоступного пункта.</summary>
    public string? DisabledHint { get; init; }
    [ObservableProperty] private bool _isEnabled = true;
    [ObservableProperty] private bool _isActive;
}

/// <summary>Корневая модель окна: навигация, текущая сессия, общие сообщения.</summary>
public sealed partial class MainViewModel : ObservableObject
{
    public MainViewModel(IAppServices services)
    {
        Services = services;
        Home = new HomeViewModel(this);
        Analysis = new AnalysisViewModel(this);
        Strategy = new StrategyViewModel(this);
        History = new HistoryViewModel(this);
        SettingsPage = new SettingsViewModel(this);
        Cleanup = new CleanupViewModel(this);
        Drivers = new DriversViewModel(this);
        Software = new SoftwareViewModel(this);
        Tweaks = new TweaksViewModel(this);
        Game = new GameViewModel(this);
        Stutter = new StutterViewModel(this);
        Resources = new ResourcesViewModel(this);
        QuickMonitor = new QuickMonitorViewModel(this);
        Nav = new ObservableCollection<NavItem>
        {
            // Значки — глифы шрифта Segoe Fluent Icons / Segoe MDL2 Assets
            new() { Title = "Главная", Icon = "\uE80F", Page = () => Home },
            new() { Title = "Анализ", Icon = "\uE9D9", Page = () => Analysis, IsEnabled = false, Header = "ОПТИМИЗАЦИЯ", DisabledHint = "Появится после анализа" },
            new() { Title = "Исправления", Icon = "\uE90F", Page = () => Strategy, IsEnabled = false, DisabledHint = "Появится после анализа" },
            new() { Title = "Сравнение", Icon = "\uE9D2", Page = () => Compare ?? (PageViewModel)Home, IsEnabled = false, DisabledHint = "Появится после сопоставимых замеров до и после" },
            new() { Title = "Драйверы", Icon = "\uE950", Page = () => Drivers, IsEnabled = false, Header = "ИНСТРУМЕНТЫ", DisabledHint = "Появится после анализа" },
            new() { Title = "Твики", Icon = "\uE70F", Page = () => Tweaks },
            new() { Title = "Игра", Icon = "\uE7FC", Page = () => Game },
            new() { Title = "Фризы", Icon = "\uE916", Page = () => Stutter },
            new() { Title = "Очистка", Icon = "\uEA99", Page = () => Cleanup },
            new() { Title = "Программы", Icon = "\uE71D", Page = () => Software },
            new() { Title = "История", Icon = "\uE81C", Page = () => History, IsFooter = true },
            new() { Title = "Настройки", Icon = "\uE713", Page = () => SettingsPage, IsFooter = true },
        };
        _currentPage = Home;
        Nav[0].IsActive = true;
        QuickMonitor.PropertyChanged += (_, e) => QuickMonitor.OnGlobalMonitorStateChanged(e.PropertyName);
    }

    public IAppServices Services { get; }
    public HomeViewModel Home { get; }
    public AnalysisViewModel Analysis { get; }
    public StrategyViewModel Strategy { get; }
    public HistoryViewModel History { get; }
    public SettingsViewModel SettingsPage { get; }
    public CleanupViewModel Cleanup { get; }
    public DriversViewModel Drivers { get; }
    public SoftwareViewModel Software { get; }
    public TweaksViewModel Tweaks { get; }
    public GameViewModel Game { get; }
    public StutterViewModel Stutter { get; }
    public ResourcesViewModel Resources { get; }
    public QuickMonitorViewModel QuickMonitor { get; }
#if DEV
    public bool ShowDeveloperTools => true;
#else
    public bool ShowDeveloperTools => false;
#endif
    public CompareViewModel? Compare { get; private set; }
    public ObservableCollection<NavItem> Nav { get; }
    public IEnumerable<NavItem> NavTop => Nav.Where(n => !n.IsFooter);
    public IEnumerable<NavItem> NavBottom => Nav.Where(n => n.IsFooter);
    public IEnumerable<NavItem> NavPrimary => Nav.Take(4);
    public IEnumerable<NavItem> NavTools => Nav.Skip(4).Where(n => !n.IsFooter);
    public string WindowTitle => $"Opti {Services.AppVersion}";

    [ObservableProperty] private PageViewModel _currentPage;
    [ObservableProperty] private TuneSession? _session;
    [ObservableProperty] private string? _toast;
    [ObservableProperty] private string? _toastColor;
    [ObservableProperty] private string? _updateMessage;
    [ObservableProperty] private string? _updateUrl;

    partial void OnCurrentPageChanged(PageViewModel? oldValue, PageViewModel newValue)
    {
        if (ReferenceEquals(oldValue, Resources) && !ReferenceEquals(newValue, Resources))
            Resources.ClearFocusReview();
        QuickMonitor?.OnClosedLoopTrialContextChanged();
        Tweaks?.OpenResourceControlsCommand.NotifyCanExecuteChanged();
        Resources?.BackToTweaksCommand.NotifyCanExecuteChanged();
        QuickMonitor?.RefreshGlobalMonitorPresentation();
    }

    partial void OnSessionChanged(TuneSession? value)
    {
        // Результат и кнопки его отката привязаны к предыдущей сессии.
        Compare = null;
        Nav[1].IsEnabled = value?.Profile is not null;
        Nav[2].IsEnabled = value?.Profile is not null;
        Nav[3].IsEnabled = false;
        Nav[4].IsEnabled = value?.Profile is not null;
        UpdateActiveNavigation(CurrentPage);
        Resources.OnSessionContextChanged();
        Home.Refresh();
        QuickMonitor.OnClosedLoopTrialOwnerChanged();
        QuickMonitor.RefreshPlanState();
        QuickMonitor.RefreshGlobalMonitorPresentation();
    }

    public void Navigate(PageViewModel page)
    {
        PublishPage(page);
        page.OnShown();
    }

    private void PublishPage(PageViewModel page)
    {
        CurrentPage = page;
        UpdateActiveNavigation(page);
    }

    // The internal resource controls retain their original page identity for
    // operation/ownership guards. Navigation presentation alone follows Tweaks.
    public PageViewModel NavigationOwnerFor(PageViewModel page) =>
        ReferenceEquals(page, Resources) ? Tweaks : page;

    private void UpdateActiveNavigation(PageViewModel page)
    {
        var owner = NavigationOwnerFor(page);
        foreach (var n in Nav)
        {
            PageViewModel? target = null;
            try { target = n.Page(); } catch { /* страница ещё не создана */ }
            // The unavailable Result route resolves to Home for historical callers. A
            // placeholder must not simultaneously highlight a second navigation item.
            n.IsActive = n.IsEnabled && ReferenceEquals(target, owner);
        }
    }

    [RelayCommand]
    private void NavigateTo(NavItem? item)
    {
        if (item is null || !Nav.Contains(item))
        {
            RecordUiIssue(DevUiIssueCode.NavigationUnavailable);
            ShowMessage("Раздел недоступен. Выберите другой пункт меню.");
            return;
        }
        if (!item.IsEnabled)
        {
            RecordUiIssue(DevUiIssueCode.NavigationUnavailable, NavigationRoute(item));
            ShowMessage(item.DisabledHint ?? "Раздел пока недоступен.");
            return;
        }
        // Только боковая панель. Внутренние переходы шага через Navigate остаются доступны.
        if (!AllowInteractiveNavigation(NavigationRoute(item))) return;
        Navigate(item.Page());
    }

    private bool AllowInteractiveNavigation(DevUiRoute target)
    {
        if (!Home.IsAnalyzing && !IsOperationBusy &&
            CurrentPage is not MeasureViewModel { FinishCommand.IsRunning: true }) return true;
        RecordUiIssue(DevUiIssueCode.NavigationBusy, target);
        ShowMessage("Дождитесь окончания текущего шага или остановите его перед переходом.");
        return false;
    }

    // Only the explicit tool child commands may use this user-facing route.
    // Recheck the real current page and busy state at execution, not just the
    // visual navigation owner. Leaving a review clears it in OnCurrentPageChanged.
    internal void OpenResourceControls()
    {
        if (!ReferenceEquals(CurrentPage, Tweaks) || Tweaks.IsBusy ||
            !AllowInteractiveNavigation(DevUiRoute.Resources)) return;
        Navigate(Resources);
    }

    internal void BackFromResourceControls()
    {
        if (!ReferenceEquals(CurrentPage, Resources) ||
            !AllowInteractiveNavigation(DevUiRoute.Tweaks)) return;
        Navigate(Tweaks);
    }

    public void ShowMessage(string text, bool error = false, DevUiIssueCode issue = DevUiIssueCode.UiError)
    {
        Toast = text;
#if DEV
        if (error) RecordUiIssue(issue);
#endif
        ToastColor = error ? Palette.Bad : Palette.Accent;
        // Обычное сообщение гаснет само; ошибку закрывает пользователь, чтобы успеть прочитать
        int version = ++_toastVersion;
        if (!error) _ = HideToastLaterAsync(version, text);
    }

    private int _toastVersion;
    private async Task HideToastLaterAsync(int version, string text)
    {
        await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(4 + text.Length / 25.0, 5, 12)));
        if (version == _toastVersion) Toast = null;
    }

    [RelayCommand] private void CloseToast() => Toast = null;

    // Окно остаётся доступным. Не ждём рабочий поток и не ставим закрытие в очередь.
    private int _applyHolds;
    internal IDisposable HoldForApply() => new ApplyHold(this);

    private sealed class ApplyHold : IDisposable
    {
        private MainViewModel? _owner;
        public ApplyHold(MainViewModel owner)
        {
            _owner = owner;
            Interlocked.Increment(ref owner._applyHolds);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _owner, null) is { } owner)
                Interlocked.Decrement(ref owner._applyHolds);
        }
    }

    public bool TryDeferWindowClose()
    {
        if (QuickMonitor.TryDeferClosedLoopTrialClose()) return true;
        if (Volatile.Read(ref _applyHolds) == 0) return false;
        ShowMessage("Идёт применение настроек. Дождитесь завершения и закройте окно ещё раз. Закрытие не отменяет изменения.");
        return true;
    }

    [RelayCommand]
    private void OpenUpdate()
    {
        if (UpdateUrl is not null) Services.OpenPath(UpdateUrl);
    }

    public void ShowCompare(CompareViewModel vm)
    {
        Services.KeepAwake(false);
        Compare = vm;
        Nav[3].IsEnabled = true;
        Navigate(vm);
    }

    /// <summary>Запуск окна: проверка обновлений и продолжение сессии после перезагрузки.</summary>
    public Task InitializeAsync() => InitializeAsync(null);

    public async Task InitializeAsync(Action? localInitializationComplete)
    {
        try { await InitializeLocalAsync(); }
        catch
        {
            QuickMonitor.ReportStartupObservationInitializationFailed();
            throw;
        }
        // The visible host may begin passive local observation only after successful local
        // history/recovery initialization. Optional network update latency must not delay it.
        localInitializationComplete?.Invoke();
        await CheckAutomaticUpdateMetadataOnceAsync();
    }

    private async Task InitializeLocalAsync()
    {
        var wf = Services.Workflow;
        TuneSession? open;
        try { open = wf.Store.LatestOpen(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Home.ReportHistoryIssue();
            throw new InvalidOperationException("Историю не удалось безопасно проверить. Откройте раздел «История»; автоматическое продолжение приостановлено.", ex);
        }
        string? resumeWarning = null;
        if (open is not null)
        {
            int notesBeforeResume = open.Notes.Count;
            Session = open;
            if (open.MonitoringReviewOnly && open.AutoMode)
            {
                // A monitor-owned session never starts or resumes the legacy automatic cycle.
                // An inconsistent persisted owner stays review-only even after restart.
                open.AutoMode = false;
                wf.Store.Save(open);
                ShowMessage(MonitoringReviewNotice, error: true);
            }
            else if (open.AutomaticApplyPending)
            {
                Home.ReportAutomaticApplyPending();
                ShowMessage("Предыдущее автоматическое применение не завершилось. Проверьте записи в «Истории»; автоматическое продолжение остановлено.", error: true);
            }
            else if (open.ResumeSuppressedByRollback)
            {
                ShowMessage("Автоматическое продолжение приостановлено после запроса на откат. Проверьте сессию в «Истории».");
            }
            else if (open.BrainReviewOnly)
            {
                // Stored Brain origin is historical only; no automatic continuation,
                // reapproval, or forced synthetic A/B on reopening the application.
                if (open.Stage < SessionStage.Applied)
                    ShowMessage("Для прежнего пакета Brain нужна новая проверка.");
            }
            else if (open.AbTests.Any(a => a.Phase == AbPhase.AwaitRebootB))
            {
#if DEV
                var exactResumeCapture = DevShareResumeTasks.Begin(open);
#endif
                var didResumeAb = await Task.Run(() => wf.ResumeAbIfRebooted(open));
#if DEV
                var exactResumeTasks = exactResumeCapture.Complete(ReferenceEquals(Session,open) ? open : null);
                if (didResumeAb && exactResumeTasks?.Cleanup is not null) DevCompletion.ResumeTask(Services, exactResumeTasks);
#endif
                if (didResumeAb)
                {
                    ShowMessage("Перезагрузка выполнена. Продолжаем A/B-проверку: замер варианта B.");
                    Navigate(MeasureViewModel.ForAbB(this));
                }
            }
            else if (open.Stage == SessionStage.AwaitingReboot)
            {
                ShowMessage("Проверяю, что изменения применились после перезагрузки…");
#if DEV
                var exactResumeCapture = DevShareResumeTasks.Begin(open);
#endif
                var check = await Task.Run(() => wf.ResumeIfRebooted(open));
#if DEV
                var exactResumeTasks = exactResumeCapture.Complete(ReferenceEquals(Session,open) ? open : null);
                if (check is not null && exactResumeTasks?.Cleanup is not null) DevCompletion.ResumeTask(Services, exactResumeTasks);
#endif
                Toast = null;
                if (check is not null)
                {
                    Session = open;
                    if ((open.AutoMode && (!check.Healthy || open.FailedFixes.Count > 0)) || (check.Healthy && check.Verified == 0))
                    {
                        open.AutoMode = false;
                        // Нет действующих записей: через «Продолжить» на главной сравнивать тоже нечего.
                        if (check.Healthy && check.Verified == 0) open.SkipMeasure = true;
                        wf.Store.Save(open);
                    }
                    if (open.AutoMode && !open.SkipMeasure && open.Before.Count > 0)
                    {
                        ShowMessage($"Перезагрузка выполнена, все изменения на месте ({check.Verified}). Продолжаю: замер после изменений.");
                        Navigate(MeasureViewModel.ForAfter(this, auto: true));
                    }
                    else
                    {
                        var apply = new ApplyViewModel(this, report: null);
                        apply.FillPostReboot(check);
                        Navigate(apply);
                    }
                }
            }
            // Session was published before recovery. The unchanged applied branch needs
            // no extra Home.Refresh: that would reread every tracked system setting.
            Session = open;
            resumeWarning = Opti.Workflow.TuneWorkflow.ResumeWarningSince(open, notesBeforeResume);
        }

        if (resumeWarning is not null) ShowMessage(resumeWarning, error: true);
        else if (Services.StartupNotice is { } notice) ShowMessage(notice);
    }

    public UserGoal SelectedGoal => Home.SelectedGoal?.Goal ?? Services.Settings.DefaultGoal;

    // ---------------- Автоматический цикл ----------------

    private bool _applying;
    private (TuneSession Session, HashSet<string> Ids)? _guidedSelection;
    private bool IsOperationBusy => QuickMonitor.IsTrialActive || _applying || Strategy.IsApplying || History.IsBusy || Software.Recent.IsBusy
        || Cleanup.CleanCommand.IsRunning || Game.PrepareCommand.IsRunning || Stutter.IsRunning
        || CurrentPage is MeasureViewModel { IsRunning: true } or MaxRunViewModel { IsBusy: true }
            or ApplyViewModel { RollbackCommand.IsRunning: true }
            or CompareViewModel { RollbackSessionCommand.IsRunning: true }
            or CompareViewModel { RollbackFixCommand.IsRunning: true };

    // Monitoring is passive and does not block navigation. Starting it during another Opti operation is refused.
    internal bool CanBeginMonitoring() => !Home.IsAnalyzing && !IsOperationBusy;
    internal bool CanPrepareMonitoringPlan(TuneSession? expectedOwner) => MainAtHome() && ReferenceEquals(Session, expectedOwner)
        && expectedOwner is not { AutomaticApplyPending: true } && !Home.RequiresAttentionForNewPlan && !Home.IsAnalyzing && !IsOperationBusy;
    private bool MainAtHome() => ReferenceEquals(CurrentPage, Home);

    private const string WaitingMessage = "Сначала перезагрузите компьютер или откатите изменения в «Истории».";
    private const string AbMeasurementMessage = "Сначала завершите A/B-замер или откатите изменения в «Истории».";
    private static string? SessionBlocker(TuneSession? s)
    {
        if (s is null) return null;
        if (s.AutomaticApplyPending)
            return "Предыдущее автоприменение требует проверки. Проверьте «Историю» и выполните новый анализ.";
        if (s.Outcome == SessionOutcome.RolledBack) return null;
        if (s.Stage == SessionStage.AwaitingReboot || s.AbTests.Any(a => a.Phase == AbPhase.AwaitRebootB))
            return WaitingMessage;
        if (s.AbTests.Any(a => a.Phase == AbPhase.MeasureB)) return AbMeasurementMessage;
        return s.FailedFixes.Count > 0
            ? "Предыдущее автоприменение требует проверки. Проверьте «Историю» и выполните новый анализ." : null;
    }

    // Загрузка, защита и обновления Windows, A/B и ручной выбор — только через «Исправления».
    internal IEnumerable<PlannedFix> AutoCandidates(TuneSession s) => s.MonitoringReviewOnly
        ? Array.Empty<PlannedFix>() : Services.Workflow.BuildPlan(s).Fixes.Where(AutoFixPolicy.IsCandidate);

    public IReadOnlyList<IFix> RecommendedFixes(TuneSession s) => s.MonitoringReviewOnly
        ? Array.Empty<IFix>() : Services.Workflow.BuildPlan(s).Fixes.Where(AutoFixPolicy.IsUnattended).Select(p => p.Fix).ToList();

    internal const string PlanAttentionNotice = "Сначала проверьте состояние сохранённых изменений в истории. Наблюдение доступно без изменений.";

    private const string MonitoringReviewNotice = "Результат наблюдения предназначен для просмотра и явного выбора исправлений. Автоматический режим для него недоступен.";

    /// <summary>«Исправить автоматически»: сначала страница настройки (что исправлять, какой тест или без теста).</summary>
    public Task StartAutoFlowAsync()
    {
        var s = Session ?? throw new InvalidOperationException("Сначала анализ.");
        if (s.MonitoringReviewOnly)
        {
            ShowMessage(MonitoringReviewNotice);
            return Task.CompletedTask;
        }
        if (SessionBlocker(s) is { } blocker)
        {
            ShowMessage(blocker);
            return Task.CompletedTask;
        }
        if (Home.RequiresAttentionForNewPlan)
        {
            ShowMessage(PlanAttentionNotice);
            return Task.CompletedTask;
        }
        if (!AutoCandidates(s).Any())
        {
            ShowMessage("Автоматически исправлять нечего — посмотрите советы в отчёте.");
            return Task.CompletedTask;
        }
        Navigate(new AutoSetupViewModel(this, s));
        return Task.CompletedTask;
    }

    private MaxOptimizer OptimizerFor(TuneSession s) => new(Services.Tweaks, Services.OsBuild, s.Profile);

    private PageViewModel NoAutomaticChanges(TuneSession s, int unverifiedTweaks = 0)
    {
        s.AutoMode = false;
        Services.KeepAwake(false);
        if (s.Stage == SessionStage.Analyzed) Services.Workflow.Store.Save(s);
        else Services.Workflow.Close(s);
        if (unverifiedTweaks > 0)
            ShowMessage($"Настройки не изменены. Не удалось подтвердить исходные значения автотвиков: {unverifiedTweaks}. " +
                "Opti пропустил их и не запустил замер. Посмотрите советы в анализе.", error: true);
        else
            ShowMessage("Настройки не изменены. Автоматически исправлять нечего. Советы доступны в отчёте.");
        return Analysis;
    }

    /// <summary>Только обратимые твики. Остановка прерывает автоцикл, но не теряет уже сделанные изменения.</summary>
    public async Task<bool> RunMaximumExtrasAsync(TuneSession s)
    {
        if (s.MonitoringReviewOnly) throw new InvalidOperationException(MonitoringReviewNotice);
        // This may continue the exact already-authorized automatic batch after
        // its first stage sets AwaitingReboot. Preserve that existing path.
        // If a newly observed unresolved issue blocks extras, use the existing
        // cancelled route to publish the prior writes instead of losing its receipt.
        if (Home.HistoryIssue is not null || Home.HasUnresolvedDriftReview || History.RecoveryNotice is not null || QuickMonitor.HasTrialRecoveryAttention)
        {
            if (!_applying || !ReferenceEquals(Session, s)) throw new InvalidOperationException(PlanAttentionNotice);
            s.AutoMode = false;
            Services.Workflow.Store.Save(s);
            Services.KeepAwake(false);
            return false;
        }
        if (History.IsBusy) throw new InvalidOperationException("Сначала дождитесь окончания отката.");
        if (s.AutomaticApplyPending || s.FailedFixes.Count > 0)
            throw new InvalidOperationException("Предыдущее автоприменение требует проверки. Проверьте «Историю» и выполните новый анализ.");
        Services.Workflow.Store.AssertCanApply(s);
        using var hold = HoldForApply();
        var page = new MaxRunViewModel(this);
        Navigate(page);
        bool saved = false;
        try
        {
            var optimizer = OptimizerFor(s);
            var status = new Progress<string>(text =>
            {
                if (page.IsBusy && !page.Token.IsCancellationRequested) page.Status = text;
            });
            var result = await optimizer.RunAsync(s.Id, null, status, page.Token);
            s.MaxSteps = result.Steps;
            foreach (var step in result.Steps) page.Add(step);
            bool canceled = result.Canceled || page.Token.IsCancellationRequested;
            if (canceled) s.AutoMode = false;
            else if (result.Steps.Any(step => step.Tone is Palette.Bad or Palette.Warn))
            {
                s.AutoMode = false;
                s.FailedFixes.Add("Не все игровые настройки удалось подтвердить.");
            }
            Services.Workflow.Store.Save(s);
            saved = true;
            return !canceled;
        }
        finally
        {
            page.Finish(saved);
            if (!saved || !s.AutoMode) Services.KeepAwake(false);
        }
    }

    /// <summary>Запуск автоцикла с выбранными параметрами.</summary>
    public Task RunAutoFlowAsync(TuneSession s) => RunAutoFlowAsync(s, manuallySelected: null);

    internal async Task RunAutoFlowAsync(TuneSession s, IReadOnlyList<string>? manuallySelected)
    {
        if (s.MonitoringReviewOnly) throw new InvalidOperationException(MonitoringReviewNotice);
        if (IsOperationBusy) throw new InvalidOperationException("Дождитесь окончания текущей операции.");
        if ((SessionBlocker(s) ?? SessionBlocker(Session)) is { } blocker)
            throw new InvalidOperationException(blocker);
        if (Home.RequiresAttentionForNewPlan) throw new InvalidOperationException(PlanAttentionNotice);
        if (!s.SkipMeasure && s.Before.Count > 0 && !AutoBaseline.CanUse(s.Before))
            throw new InvalidOperationException(AutoBaseline.RetryNotice);
        Services.Workflow.Store.AssertCanApply(s);
        _guidedSelection = null;
        if (manuallySelected is not null)
        {
            s.Maximum = false;
            s.AutoFixIds = manuallySelected.ToList();
            _guidedSelection = (s, manuallySelected.ToHashSet(StringComparer.OrdinalIgnoreCase));
        }
        Session = s;
        if (s.Maximum && AutoFixes(s).Count == 0)
        {
            var readiness = OptimizerFor(s).CheckTweaks();
            if (readiness.Pending == 0)
            {
                Navigate(NoAutomaticChanges(s, readiness.Unverified));
                return;
            }
        }
        s.AutoMode = true;
        Services.Workflow.Store.Save(s);
        if (s.SkipMeasure || s.Before.Count > 0) await ApplyAndPublishAsync(s);
        else Navigate(MeasureViewModel.ForBefore(this, auto: true));
    }

    /// <summary>Сохранённые идентификаторы могут только сузить текущий план, но не расширить разрешения.</summary>
    public IReadOnlyList<IFix> AutoFixes(TuneSession s)
    {
        var candidates = AutoCandidates(s);
        if (!s.Maximum && _guidedSelection is { } choice && ReferenceEquals(choice.Session, s))
            candidates = candidates.Where(p => choice.Ids.Contains(p.Fix.Id));
        else
            candidates = candidates.Where(AutoFixPolicy.IsUnattended);
        return candidates.Where(p => s.AutoFixIds is null || s.AutoFixIds.Contains(p.Fix.Id, StringComparer.OrdinalIgnoreCase))
            .Select(p => p.Fix).ToList();
    }

    /// <summary>Шаг автоцикла после замера «до».</summary>
    public Task ApplyRecommendedAsync() => ApplyAndPublishAsync(Session!);

    private async Task ApplyAndPublishAsync(TuneSession s)
    {
        PageViewModel page;
        using (HoldForApply())
        {
            page = await ApplyRecommendedNavigateAsync(s);
            PublishPage(page);
        }
        // OnShown может сразу запустить замер «после». Он не удерживает окно.
        page.OnShown();
    }

    private async Task<PageViewModel> ApplyRecommendedNavigateAsync(TuneSession s)
    {
        if (s.MonitoringReviewOnly) throw new InvalidOperationException(MonitoringReviewNotice);
        if (IsOperationBusy) throw new InvalidOperationException("Дождитесь окончания текущей операции.");
        if (SessionBlocker(s) is { } blocker) throw new InvalidOperationException(blocker);
        if (Home.RequiresAttentionForNewPlan) throw new InvalidOperationException(PlanAttentionNotice);
        if (!s.AutoMode) throw new InvalidOperationException("Автоплан не активен. Проверьте результат или выберите новый план.");
        if (!s.SkipMeasure && !AutoBaseline.CanUse(s.Before))
        {
            s.AutoMode = false;
            _guidedSelection = null;
            Services.KeepAwake(false);
            Services.Workflow.Store.Save(s);
            throw new InvalidOperationException(AutoBaseline.RetryNotice);
        }
        _applying = true;
        try
        {
            var fixes = AutoFixes(s);
            _guidedSelection = null;
#if DEV
            var exactResumeCapture = DevShareResumeTasks.Begin(s);
#endif
            var report = await Task.Run(() => Services.Workflow.Apply(s, fixes, Services.ResumeExePath));
#if DEV
            DevCompletion.Action(Services, report, resumeTasks: exactResumeCapture.Complete(ReferenceEquals(Session,s) ? s : null));
#endif
            Session = s;
            // Workflow already persisted AutoMode=false with the terminal uncertain
            // receipt. A failed zero-row or fully compensated result also stops the
            // automatic cycle; never start extras/after just because no row remains.
            if (report.RequiresAutomaticReview) s.AutoMode = false;
            // Состояние могло измениться уже после анализа. Если сами исправления ничего
            // не записали, сверяем журнал до и после твиков, а не текст или цвет шага.
            int ActiveChanges() => Services.Journal.GetAll().Count(r => r.SessionId == s.Id && !r.RolledBack);
            bool noWrites = report.Results.All(r => r.Changes.Count == 0);
            int previous = noWrites && s.Maximum ? ActiveChanges() : 0;
            bool canceled = s.AutoMode && s.Maximum && !await RunMaximumExtrasAsync(s);
            bool reboot = report.RebootRequired || s.RebootRequired;
            // При отмене AutoMode уже снят. Не предлагаем измерять эффект, если не было
            // ни одной записи. Отказ или недоступный журнал не подтверждают отсутствие изменений.
            bool canceledWithoutWrites = false;
            if (canceled && !reboot && !s.SkipMeasure && s.Before.Count > 0 && noWrites && previous == 0
                && s.MaxSteps is { Count: 0 } && s.AppliedFixIds.Count == 0 && s.FailedFixes.Count == 0
                && report.Results.All(r => r.Outcome == Opti.Fixes.Services.FixOutcome.NothingToChange))
            {
                try { canceledWithoutWrites = !Services.Journal.GetAll().Any(r => Opti.Workflow.TuneWorkflow.OwnsChange(s, r)); }
                catch { /* Оставляем обычную проверку записей и возможность отката. */ }
            }
            if (canceledWithoutWrites || s.AutoMode && !reboot && noWrites && (!s.Maximum || ActiveChanges() == previous))
            {
                if (!canceledWithoutWrites && s.FailedFixes.Count == 0) return NoAutomaticChanges(s);
                // Причины остановки должны остаться видны и без замера «после».
                s.AutoMode = false;
                s.SkipMeasure = true;
                Services.Workflow.Store.Save(s);
                Services.KeepAwake(false);
                return new ApplyViewModel(this, report)
                {
                    Headline = canceledWithoutWrites ? "Оптимизация остановлена. Настройки не изменены."
                        : "Настройки не изменены. Проверьте причины ниже.",
                    NextText = "Замера «после» не будет. Отчёт доступен в «Истории».",
                };
            }
            if (s.AutoMode && !reboot && !s.SkipMeasure) return MeasureViewModel.ForAfter(this, auto: true);

            Services.KeepAwake(false);
            var vm = new ApplyViewModel(this, report) { RebootRequired = reboot };
            if (canceled)
            {
                vm.Headline = "Оптимизация остановлена. Уже сделанные изменения сохранены в «Истории».";
                if (!reboot) vm.NextText = "Замер «после» не запущен. Продолжите вручную или откатите изменения.";
                vm.SuggestRollback = true;
            }
            else if (report.StoppedForReview)
            {
                bool retained = report.Results.Any(r => r.Changes.Count > 0 || r.CompensationIncomplete);
                vm.SuggestRollback = retained;
                if (!retained && report.UnrecordedReadbackCount == 0 && report.Results.All(r => r.Compensation is null))
                    vm.Headline = "Автоплан остановлен. В отчёте нет подтверждённых записей изменений этого запуска.";
                if (!reboot)
                    vm.NextText = (report.Results.Any(r => r.Outcome == Opti.Fixes.Services.FixOutcome.Skipped)
                        ? "Остальные исправления не выполнялись. " : "") +
                        "Автоцикл остановлен. Проверьте записи в «Истории»." +
                        (retained && s.Before.Count > 0 && !s.SkipMeasure
                            ? " Ручной замер будет только ориентировочным." : "");
            }
            else if (!s.AutoMode)
            {
                vm.SuggestRollback = true;
                if (!reboot) vm.NextText = s.Before.Count > 0
                    ? "Автоцикл приостановлен. Можно откатить изменения или вручную провести ориентировочный замер."
                    : "Автоцикл приостановлен. Можно откатить изменения или перейти в «Историю».";
            }
            else if (s.SkipMeasure)
                vm.NextText = reboot
                    ? "Нужна перезагрузка. Сохраните работу и перезагрузите компьютер, когда удобно. Замер пропущен."
                    : "Замер пропущен, поэтому эффект не доказан. Изменения можно откатить в «Истории».";
            return vm;
        }
        catch
        {
            Services.KeepAwake(false);
            throw;
        }
        finally { _applying = false; }
    }
}
