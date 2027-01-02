using CommunityToolkit.Mvvm.Input;
using Opti.Core.Fixes;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

public sealed partial class HomeViewModel
{
    internal enum PrimaryKind { History, Resume, BrainReview, OrdinaryReview, Report, ContinueAnalyze, Analyze, BackgroundReview, BackgroundAnalyze, Brain, AttentionBrain }

    // The WPF DataTemplate uses this exact immutable object for caption, hint
    // and command parameter. It is not approval to apply or change anything.
    public sealed class PrimaryActionCard
    {
        internal PrimaryActionCard(PrimaryKind kind, TuneSession? owner, string title, string hint, string planKey, object? receipt, bool hasDetails)
        {
            Kind=kind;Owner=owner;Title=title;Hint=hint;PlanKey=planKey;Receipt=receipt;HasDetails=hasDetails;
            Stage=owner?.Stage;Outcome=owner?.Outcome;Goal=owner?.Goal;
            OwnerId=owner?.Id;CreatedAt=owner?.CreatedAt;
            Profile=owner?.Profile;Findings=owner?.Findings;
        }
        public string Title { get; }
        // Presentation only; derived from the exact selected route, not from
        // a result string, score or presumed effect on performance.
        public string Heading => Kind switch
        {
            PrimaryKind.History => "Требуется внимание",
            PrimaryKind.AttentionBrain => "Проверка ПК",
            PrimaryKind.Resume => "Есть незавершённый шаг",
            PrimaryKind.BrainReview or PrimaryKind.OrdinaryReview => "Есть исправления",
            PrimaryKind.Report => "Проверка завершена",
            PrimaryKind.BackgroundReview => "Фон собрал данные",
            PrimaryKind.BackgroundAnalyze => "Следующая проверка",
            PrimaryKind.Analyze when Profile is null => "Проверка ПК",
            PrimaryKind.ContinueAnalyze or PrimaryKind.Analyze => "Следующая проверка",
            _ => "Проверка ПК",
        };
        // Existing app glyphs communicate the available route, never a score or
        // confirmed success. Heading and title remain the accessible labels.
        public string StateGlyph => Kind switch
        {
            PrimaryKind.History => "\uE7BA",
            PrimaryKind.Resume => "\uE823",
            PrimaryKind.BrainReview or PrimaryKind.OrdinaryReview => "\uE90F",
            PrimaryKind.Report or PrimaryKind.BackgroundReview => "\uE946",
            _ => "\uE9D9",
        };
        public string Hint { get; }
        public bool HasDetails { get; }
        internal PrimaryKind Kind { get; }
        internal TuneSession? Owner { get; }
        internal SessionStage? Stage { get; }
        internal SessionOutcome? Outcome { get; }
        internal UserGoal? Goal { get; }
        internal string? OwnerId { get; }
        internal DateTimeOffset? CreatedAt { get; }
        internal object? Profile { get; }
        internal object? Findings { get; }
        internal string PlanKey { get; }
        internal object? Receipt { get; }
        internal bool SameRoute(PrimaryActionCard other) =>
            Kind==other.Kind && ReferenceEquals(Owner,other.Owner) && Stage==other.Stage && Outcome==other.Outcome &&
            Goal==other.Goal && OwnerId==other.OwnerId && CreatedAt==other.CreatedAt &&
            ReferenceEquals(Profile,other.Profile) && ReferenceEquals(Findings,other.Findings) &&
            PlanKey==other.PlanKey && ReferenceEquals(Receipt,other.Receipt) && HasDetails==other.HasDetails && Title==other.Title && Hint==other.Hint;
    }

    private PrimaryActionCard? _primaryAction;
    private bool _primaryInitialized, _primarySubscribed, _refreshingPrimary;

    public PrimaryActionCard? PrimaryAction
    {
        get
        {
            if (!_primaryInitialized) RefreshPrimaryAction();
            return _primaryAction;
        }
    }

    public bool ShowSecondarySessionAction => PrimaryAction?.Kind != PrimaryKind.Resume;
    public bool ShowSecondaryAnalyze => PrimaryAction?.Kind is not (PrimaryKind.Analyze or PrimaryKind.ContinueAnalyze or PrimaryKind.BackgroundAnalyze) &&
        !(PrimaryAction?.Kind == PrimaryKind.AttentionBrain && RequiresAttentionForNewPlan);
    public bool ShowSecondaryBrain => PrimaryAction?.Kind is PrimaryKind.BackgroundReview or PrimaryKind.BackgroundAnalyze;

    private void EnsurePrimarySubscriptions()
    {
        if (_primarySubscribed || Main.QuickMonitor is not { } q || Main.History is not { } history) return;
        _primarySubscribed=true;
        // These are notifications only, never another monitor or polling timer.
        q.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(QuickMonitorViewModel.HasResult) or nameof(QuickMonitorViewModel.HasReviewPlan)
                or nameof(QuickMonitorViewModel.PostActionText) or nameof(QuickMonitorViewModel.CanStart)
                or nameof(QuickMonitorViewModel.IsRunning) or nameof(QuickMonitorViewModel.IsTrialActive)
                or nameof(QuickMonitorViewModel.HasTrialRecoveryAttention) or nameof(QuickMonitorViewModel.PlanText)
                or nameof(QuickMonitorViewModel.HasFlightRecorderHistory))
            {
                if (e.PropertyName == nameof(QuickMonitorViewModel.HasTrialRecoveryAttention)) NotifyAttentionChanged();
                RefreshPrimaryAction();
            }
        };
        history.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(HistoryViewModel.IsBusy) or nameof(HistoryViewModel.RecoveryNotice))
            {
                if (e.PropertyName == nameof(HistoryViewModel.RecoveryNotice)) NotifyAttentionChanged();
                RefreshPrimaryAction();
            }
        };
    }

    internal void RefreshPrimaryAction()
    {
        if (_refreshingPrimary || Main.QuickMonitor is null || Main.History is null) return;
        _refreshingPrimary=true;
        try
        {
            EnsurePrimarySubscriptions();
            var next=ChoosePrimary();
            _primaryInitialized=true;
            if ((_primaryAction is null && next is null) ||
                (_primaryAction is { } current && next is not null && current.SameRoute(next)))
            {
                ExecutePrimaryCommand.NotifyCanExecuteChanged();
                OpenPrimaryDetailsCommand.NotifyCanExecuteChanged();
                ExecuteOptionalBrainCommand.NotifyCanExecuteChanged();
                return;
            }
            _primaryAction=next;
            OnPropertyChanged(nameof(PrimaryAction));
            OnPropertyChanged(nameof(ShowSecondarySessionAction));
            OnPropertyChanged(nameof(ShowSecondaryAnalyze));
            OnPropertyChanged(nameof(ShowSecondaryBrain));
            ExecutePrimaryCommand.NotifyCanExecuteChanged();
            OpenPrimaryDetailsCommand.NotifyCanExecuteChanged();
            ExecuteOptionalBrainCommand.NotifyCanExecuteChanged();
        }
        finally { _refreshingPrimary=false; }
    }

    private string? OrdinaryPlanKey(TuneSession s)
    {
        if (!ReferenceEquals(_checkedSession,s) || !ReferenceEquals(Main.Session,s) || s.Profile is not { } profile ||
            s.Stage is not (SessionStage.Analyzed or SessionStage.MeasuredBefore) || s.Outcome==SessionOutcome.RolledBack ||
            s.MonitoringReviewOnly || s.BrainReviewOnly || s.AutoMode || s.Maximum || s.AutomaticApplyPending ||
            HistoryIssue is not null || BlocksNewSession(NextFor(s)) ||
            UniversalOptimizationReview.From(s)?.PauseReason is not null) return null;
        try
        {
            // Only ordinary-plan options that can reach the normal explicit review.
            // Separate A/B-only and ambiguous bulk registry choices are not a reason
            // to tell the user there is a normal one-step improvement.
            var ids=Main.Services.Workflow.BuildPlan(s).Fixes.Where(p=>!p.ApplySeparately &&
                p.Fix.Id is not (FixIds.RegistryPerfDefaults or FixIds.RegistrySecurityDefaults) &&
                (p.Fix.Id!=FixIds.StartupDisable || StartupDisableFix.SelectableStartupItems(profile.Background.StartupItems).Any()))
                .Select(p=>p.Fix.Id).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            return string.Join("|",ids); // empty is a successfully built plan without normal review options
        }
        catch(Exception) { return null; }
    }

    private static bool StoredApplyRequiresAttention(TuneSession s) =>
        s.AutomaticApplyPending || s.ResumeSuppressedByRollback || s.Outcome is SessionOutcome.RolledBack or SessionOutcome.Worse ||
        s.FailedFixes.Count>0 || s.PostReboot is { Healthy:false } || (s.RebootRequired && s.PostReboot is not { Healthy:true }) ||
        s.Notes.Any(n=>n.StartsWith("Откат ",StringComparison.Ordinal));

    private string NamedStoredActions(TuneSession s)
    {
        // Persisted summary only; no raw failed messages, values or identifiers.
        var titles=s.AppliedFixIds.Take(128).Select(id=>Main.Services.Workflow.Catalog.FirstOrDefault(f=>f.Id==id))
            .OfType<IFix>().Select(f=>QuickMonitorViewModel.ReceiptFixTitle(f.Id,f.Title,s.BrainReviewOnly,exactSingleGame:false))
            .Distinct().Take(3).ToArray();
        return (titles.Length==0?"Подробности сохранённых действий доступны в истории.":"В сессии отмечены применёнными: "+string.Join("; ",titles)+".")+
            " Это не подтверждение текущего состояния или выигрыша FPS.";
    }

    private PrimaryActionCard? ChoosePrimary()
    {
        var q=Main.QuickMonitor;
        if (q is null || Main.CurrentPage!=this || !IsIdle || q.IsRunning || Main.History.IsBusy || !Main.CanBeginMonitoring()) return null;
        var s=Main.Session;
        PrimaryActionCard Card(PrimaryKind kind,string title,string hint,string key="",object? receipt=null,bool hasDetails=false)
            =>new(kind,s,title,hint,key,receipt,hasDetails);
        var step=NextFor(s);
        PrimaryActionCard AttentionCard(string hint, object? receipt=null, bool hasDetails=false) =>
            Card(PrimaryKind.AttentionBrain,"Ускорить",q.Available ? hint
                : "Системное наблюдение недоступно. Проверьте историю.",step.ToString(),receipt,hasDetails);

        // An unresolved prior change blocks fresh write authority, not independent
        // read-only system observation. Keep the existing owner and explicit
        // recovery/continue commands in the secondary section.
        if (RequiresAttentionForNewPlan)
            return AttentionCard("Проверка без изменений. Исправления — после проверки истории.");

        // The existing monitoring receipt remains the only source of a Brain batch.
        if (s is { MonitoringReviewOnly:true } && q.HasReviewPlan && q.ReviewPlanCommand.CanExecute(null) &&
            q.ReviewedDefaultFixIdsFor(s) is { Count:>0 } ids)
            return Card(PrimaryKind.BrainReview,"Улучшить ПК","Посмотрите исправления перед применением.",
                string.Join("|",ids.Order(StringComparer.Ordinal)));
        if (s is not null && OrdinaryPlanKey(s) is { } ordinary)
        {
            if (ordinary.Length>0)
                return Card(PrimaryKind.OrdinaryReview,"Улучшить ПК","Анализ завершён. Посмотрите подходящие исправления; обязательного A/B нет, применение подтверждается отдельно.",ordinary);
            // The exact accepted report may be incomplete but is still useful.
            // Do not turn unavailable collectors into an endless re-scan loop.
            return Card(PrimaryKind.Report,"Посмотреть отчёт",s.Profile?.CollectorErrors.Count>0
                ? "Часть проверок недоступна. Нет доступных обычных исправлений; посмотрите собранные сведения и причины неполноты. Повторный анализ доступен отдельно."
                : s.Findings.Count==0
                    ? "В завершённом анализе нет записанных находок. Это не доказательство отсутствия всех проблем."
                    : "По этому анализу нет доступных обычных исправлений. Посмотрите наблюдения и рекомендации без повторного запуска.");
        }

        if (s is not null && q.HomeApplyReceiptToken(s) is { } receipt)
        {
            string named=q.HomeNamedAppliedActions(s)??"Доступен исходный отчёт применения; эффект не измерен.";
            if (q.HomeApplyRequiresAttention(s) || StoredApplyRequiresAttention(s))
                return AttentionCard(named+" Требуется проверка результата. Новое наблюдение не меняет настройки.",receipt,hasDetails:true);
            return CanAnalyze()?Card(PrimaryKind.ContinueAnalyze,"Продолжить оптимизацию",
                named+" Следующий шаг — новый анализ без изменений.",receipt:receipt,hasDetails:true):null;
        }
        if (s is not null && (q.HomeApplyRequiresAttention(s) || s.Outcome==SessionOutcome.RolledBack))
            return AttentionCard("Проверьте изменения или откат в истории. Новое наблюдение не меняет настройки.");
        if (s is { Stage:>=SessionStage.Applied, AppliedAt:not null })
        {
            if (StoredApplyRequiresAttention(s))
                return AttentionCard(NamedStoredActions(s)+" Есть замечания к сохранённому результату. Новое наблюдение не меняет настройки.",hasDetails:true);
            return CanAnalyze()?Card(PrimaryKind.ContinueAnalyze,"Продолжить оптимизацию",
                NamedStoredActions(s)+" Следующий шаг — новый анализ без изменений.",hasDetails:true):null;
        }

        if (q.HasResult || s?.Profile is not null || !q.Available)
        {
            string hint;
            if(q.LastBrainDecision?.StabilityStop==true)
                hint="Сначала проверьте стабильность. Обычный анализ ничего не меняет и не наследует разрешение Brain.";
            else if(q.BrainObservation?.AllowsCurrentConfigurationReview==false && s is not { MonitoringReviewOnly:false, Profile:not null })
                hint="Наблюдения недостаточно для проверки текущих настроек. Обычный анализ ничего не меняет.";
            else if(s is { MonitoringReviewOnly:true } && q.LastBrainDecision?.ReviewCandidates.Count>0)
                hint="Предыдущий план больше не подтверждён. Обычный анализ создаст отдельный отчёт без изменений.";
            else if(s?.Profile is { } profile && profile.CollectorErrors.Count>0)
                hint="Часть данных недоступна. Новый анализ только читает настройки.";
            else if(s is { Profile:not null, Findings.Count:0 })
                hint="В анализе нет записанных находок. Это не доказательство отсутствия всех проблем; повторная проверка не меняет настройки.";
            else if(s is { MonitoringReviewOnly:true })
                hint="Нет свежих подтверждённых исправлений Brain. Обычный анализ создаст отдельный отчёт без изменений.";
            else
                hint="По текущим находкам нет подходящего обычного плана. Советы доступны в анализе; проверка не меняет настройки.";
            return CanAnalyze()?Card(PrimaryKind.Analyze,"Проверить настройки",hint):null;
        }
        if (!(q.CanStart && q.StartBrainCommand.CanExecute(null))) return null;
        // Only the otherwise-cold route may use already completed passive history.
        // All actual recovery, result, review and ordinary session routes take precedence.
        if (q.PendingHomeFlightReviewToken() is { } background)
            return Card(PrimaryKind.BackgroundReview,"Посмотреть наблюдения",
                "Системные данные уже собраны. Без нового замера.",receipt:background);
        if (q.AcknowledgedHomeFlightReviewToken() is { } acknowledged)
            return CanAnalyze()?Card(PrimaryKind.BackgroundAnalyze,"Проверить настройки",
                "Фоновые наблюдения просмотрены. Проверка настроек без изменений.",receipt:acknowledged):null;
        return Card(PrimaryKind.Brain,"Ускорить","Проверка от 5 минут. Без изменения настроек.");
    }

    private bool CanExecutePrimary(PrimaryActionCard? displayed) => displayed is not null &&
        ReferenceEquals(displayed,_primaryAction) && Main.CurrentPage==this && IsIdle && !Main.QuickMonitor.IsRunning && !Main.History.IsBusy &&
        (displayed.Kind != PrimaryKind.AttentionBrain || Main.QuickMonitor.CanStart && Main.CanBeginMonitoring());

    [RelayCommand(CanExecute=nameof(CanExecutePrimary))]
    private async Task ExecutePrimaryAsync(PrimaryActionCard? displayed)
    {
        // Re-evaluate the exact displayed action after recovery checks. A stale
        // button must not silently launch another analysis, plan or operation.
        CheckPendingHistory();
        if (!CanExecutePrimary(displayed) || ChoosePrimary() is not { } live || !displayed!.SameRoute(live))
        {
            RefreshPrimaryAction();
            Main.ShowMessage("Состояние проверки изменилось. Посмотрите обновлённый следующий шаг.");
            return;
        }
        switch(displayed.Kind)
        {
            case PrimaryKind.History:
                OpenHistory();break;
            case PrimaryKind.Resume:
                ContinueSession();break;
            case PrimaryKind.BrainReview:
                if(Main.QuickMonitor.ReviewPlanCommand.CanExecute(null))Main.QuickMonitor.ReviewPlanCommand.Execute(null);
                break;
            case PrimaryKind.OrdinaryReview:
                // The ordinary analysis is the exact current checked owner. Use
                // the existing analysis command and its own eligibility guard.
                Main.Navigate(Main.Analysis);
                if(displayed.Owner is { } ordinaryOwner && ReferenceEquals(Main.Session,ordinaryOwner) &&
                    OrdinaryPlanKey(ordinaryOwner)==displayed.PlanKey && Main.Analysis.SkipToStrategyCommand.CanExecute(null))
                    Main.Analysis.SkipToStrategyCommand.Execute(null);
                else Main.ShowMessage("План недоступен. Проверьте текущий анализ; настройки не изменены.");
                break;
            case PrimaryKind.Report:
                if(OpenLastReportCommand.CanExecute(null))OpenLastReportCommand.Execute(null);
                break;
            case PrimaryKind.BackgroundReview:
                if(!Main.QuickMonitor.TryOpenHomeFlightReview(displayed.Receipt))
                {
                    RefreshPrimaryAction();
                    Main.ShowMessage("Фоновые данные изменились. Посмотрите обновлённый следующий шаг.");
                }
                break;
            case PrimaryKind.BackgroundAnalyze:
            case PrimaryKind.ContinueAnalyze:
            case PrimaryKind.Analyze:
                if(AnalyzeCommand.CanExecute(null))await AnalyzeCommand.ExecuteAsync(null);
                break;
            case PrimaryKind.AttentionBrain:
            case PrimaryKind.Brain:
                await RunGuidedBrainAsync(displayed!);
                break;
        }
    }

    private bool CanExecuteOptionalBrain(PrimaryActionCard? displayed) =>
        displayed?.Kind is PrimaryKind.BackgroundReview or PrimaryKind.BackgroundAnalyze &&
        CanExecutePrimary(displayed) && Main.QuickMonitor.StartBrainCommand.CanExecute(null);

    [RelayCommand(CanExecute=nameof(CanExecuteOptionalBrain))]
    private async Task ExecuteOptionalBrainAsync(PrimaryActionCard? displayed)
    {
        CheckPendingHistory();
        if (!CanExecuteOptionalBrain(displayed) || ChoosePrimary() is not { } live || !displayed!.SameRoute(live))
        {
            RefreshPrimaryAction();
            Main.ShowMessage("Состояние проверки изменилось. Посмотрите обновлённый следующий шаг.");
            return;
        }
        await RunGuidedBrainAsync(displayed!);
    }

    // Only the explicit Home start can guide the user straight to the existing
    // review. A background observer, cancelled/stale run or user navigation never
    // changes pages; no application command or write authority is acquired here.
    private async Task RunGuidedBrainAsync(PrimaryActionCard displayed)
    {
        var q = Main.QuickMonitor;
        if (!q.StartBrainCommand.CanExecute(null)) return;
        var source = Main.Services.SystemMonitoring;
        var clock = Main.Services.MonitoringClock;
        int leftHome = 0;
        System.ComponentModel.PropertyChangedEventHandler observeNavigation = (_, e) =>
        {
            if ((e.PropertyName == nameof(MainViewModel.CurrentPage) || string.IsNullOrEmpty(e.PropertyName)) &&
                !ReferenceEquals(Main.CurrentPage, this))
                Interlocked.Exchange(ref leftHome, 1);
        };
        Main.PropertyChanged += observeNavigation;
        try
        {
            if (displayed.Kind == PrimaryKind.AttentionBrain)
            {
                await q.StartAttentionObservationAsync();
                return; // A diagnostic-only start cannot turn into a review even if attention clears.
            }
            await q.StartBrainCommand.ExecuteAsync(null);
            if (Volatile.Read(ref leftHome) != 0 || !ReferenceEquals(Main.CurrentPage, this) ||
                !ReferenceEquals(source, Main.Services.SystemMonitoring) ||
                !ReferenceEquals(clock, Main.Services.MonitoringClock)) return;
            CheckPendingHistory();
            // Re-evaluate the exact new live owner, fresh batch and recovery state.
            // Opening Strategy only presents preselected compatible settings. Its
            // own immutable explicit confirmation and guarded readback still apply.
            if (Volatile.Read(ref leftHome) == 0 && ChoosePrimary() is { Kind: PrimaryKind.BrainReview,
                Owner: { BrainReviewOnly: true } owner } && !ReferenceEquals(owner, displayed.Owner) &&
                ReferenceEquals(owner, Main.Session) && q.ReviewPlanCommand.CanExecute(null))
                q.ReviewPlanCommand.Execute(null);
        }
        finally { Main.PropertyChanged -= observeNavigation; }
    }

    private bool CanOpenPrimaryDetails(PrimaryActionCard? displayed) =>
        displayed?.HasDetails==true && CanExecutePrimary(displayed);

    [RelayCommand(CanExecute=nameof(CanOpenPrimaryDetails))]
    private void OpenPrimaryDetails(PrimaryActionCard? displayed)
    {
        if(!CanOpenPrimaryDetails(displayed) || ChoosePrimary() is not { } live || !displayed!.SameRoute(live))
        {
            RefreshPrimaryAction();
            Main.ShowMessage("Состояние проверки изменилось. Посмотрите обновлённый следующий шаг.");
            return;
        }
        if(displayed.Receipt is not null)
        {
            if(displayed.Owner is { } owner && Main.QuickMonitor.HomeAppliedReceiptFor(owner,displayed.Receipt) is { } report)
                Main.Navigate(new ApplyViewModel(Main,report));
            else
            {
                RefreshPrimaryAction();
                Main.ShowMessage("Исходный отчёт применения больше недоступен. Проверьте историю.");
            }
        }
        else OpenHistory();
    }
}
