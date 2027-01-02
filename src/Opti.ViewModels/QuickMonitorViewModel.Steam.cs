using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

public sealed partial class QuickMonitorViewModel
{
    // UI-dispatcher-owned optional cooperative review. No Steam client API, process
    // mutation, network probe, setting write, extra timer or monitoring request.
    private enum SteamStage { None, Offer, AwaitingPause, AwaitingLimit, WaitingWindow, AwaitingPersistence, Comparison, Dismissed }
    private sealed record SteamContext(IMonitoringService Service, TimeProvider Clock, TuneSession? Session,
        CancellationTokenSource Lifetime, object Owner, SteamCooperativeReview Review);
    private readonly record struct SteamStamp(long Tick, long Frequency, DateTimeOffset Utc);
    private SteamContext? _steamContext;
    private SteamStage _steamStage;
    private bool _steamRateLimit, _steamChangeWasConfirmed;
    private MonitoringResult? _steamCandidate;
    private SteamStamp _steamStamp, _steamApprovedStamp;
    private DateTimeOffset _steamPersistenceEndUtc;
    [ObservableProperty] private string? _steamCooperativeText;
    public bool HasSteamCooperativeCard => SteamContextCurrent() && _steamStage is not (SteamStage.None or SteamStage.Dismissed);
    public bool CanConfirmSteamDownloading => SteamContextCurrent() && _steamStage == SteamStage.Offer && _steamCandidate is not null &&
        SteamWithin(_steamStamp,TimeSpan.FromMinutes(2), out var now) && now.Utc >= _steamCandidate.EndedUtc && now.Utc-_steamCandidate.EndedUtc<=TimeSpan.FromMinutes(2);
    public bool CanConfirmSteamPaused => SteamContextCurrent() && _steamStage == SteamStage.AwaitingPause && SteamWithin(_steamStamp,TimeSpan.FromMinutes(2),out _);

    public bool CanConfirmSteamLimited => SteamContextCurrent() && _steamStage == SteamStage.AwaitingLimit && SteamWithin(_steamStamp,TimeSpan.FromMinutes(2),out _);

    public bool CanConfirmSteamPersistence
    {
        get
        {
            var context=_steamContext;
            if(context is null || !SteamContextCurrent() || _steamStage!=SteamStage.AwaitingPersistence ||
                !SteamWithin(_steamStamp,TimeSpan.FromMinutes(2),out _) || !ReferenceEquals(_steamContext,context) ||
                !SteamWithin(_steamApprovedStamp,TimeSpan.FromMinutes(15),out var now))return false;
            return ReferenceEquals(_steamContext,context) && SteamContextCurrent() && _steamStage==SteamStage.AwaitingPersistence &&
                _steamPersistenceEndUtc!=default && now.Utc>=_steamPersistenceEndUtc && now.Utc-_steamPersistenceEndUtc<=TimeSpan.FromMinutes(2);
        }
    }
    public string SteamPersistenceButtonText => _steamRateLimit ? "Лимит и загрузка сохранялись" : "Загрузка оставалась на паузе";
    public string SteamPersistenceHelpText => _steamRateLimit
        ? "Подтверждаю, что всю указанную проверку та же незавершённая загрузка продолжала получать данные по сети с тем же сниженным лимитом, игра и нужные программы работали без изменения сценария. Если загрузка завершилась, остановилась или стала установкой/копированием, выберите «Условия изменились / не знаю»."
        : "Подтверждаю, что всю указанную проверку та же незавершённая загрузка оставалась на вручную установленной паузе, игра и нужные программы работали без изменения сценария. Если она возобновилась, завершилась или изменила фазу, выберите «Условия изменились / не знаю».";

    private bool SteamContextCurrent() => _steamContext is { } c && !_shutdown && StartupObservationEnabled &&
        ReferenceEquals(_startupLifetime,c.Lifetime) && !c.Lifetime.IsCancellationRequested && _startupHolds==0 &&
        _active is null && !IsTrialActive && main.CanBeginMonitoring() && ReferenceEquals(main.Session,c.Session) &&
        ReferenceEquals(main.Services.SystemMonitoring,c.Service) && ReferenceEquals(main.Services.MonitoringClock,c.Clock);

    private static bool TrySteamStamp(TimeProvider clock,out SteamStamp stamp)
    {
        stamp=default;
        try
        {
            long frequency=clock.TimestampFrequency; var sample=new SteamStamp(clock.GetTimestamp(),frequency,clock.GetUtcNow());
            if(frequency<=0 || clock.TimestampFrequency!=frequency || sample.Tick<0 || sample.Utc==default || sample.Utc.Offset!=TimeSpan.Zero) return false;
            stamp=sample;return true;
        }
        catch(Exception) { return false; }
    }
    private bool SteamWithin(SteamStamp from,TimeSpan maximum,out SteamStamp now)
    {
        now=default;
        if(_steamContext is not { } c || !TrySteamStamp(c.Clock,out now) || from.Frequency<=0 ||
            now.Frequency!=from.Frequency || now.Tick<from.Tick || now.Utc<from.Utc) return false;
        decimal ticks=((decimal)now.Tick-from.Tick)*TimeSpan.TicksPerSecond/now.Frequency;
        var wall=now.Utc-from.Utc;
        return ticks<=maximum.Ticks && wall<=maximum && Math.Abs(ticks-wall.Ticks)<=TimeSpan.FromSeconds(2).Ticks;
    }
    private void PublishSteamState(SteamStage stage,string? text)
    {
        _steamStage=stage; SteamCooperativeText=text;
        OnPropertyChanged(nameof(HasSteamCooperativeCard));
        OnPropertyChanged(nameof(CanConfirmSteamDownloading)); OnPropertyChanged(nameof(CanConfirmSteamPaused));
        OnPropertyChanged(nameof(CanConfirmSteamLimited));
        OnPropertyChanged(nameof(CanConfirmSteamPersistence)); OnPropertyChanged(nameof(SteamPersistenceButtonText)); OnPropertyChanged(nameof(SteamPersistenceHelpText));
        ConfirmSteamDownloadingCommand.NotifyCanExecuteChanged(); ConfirmSteamPausedCommand.NotifyCanExecuteChanged();
        ConfirmSteamNetworkDownloadingCommand.NotifyCanExecuteChanged(); ConfirmSteamLimitedCommand.NotifyCanExecuteChanged();
        ConfirmSteamPersistenceCommand.NotifyCanExecuteChanged(); DeclineSteamPersistenceCommand.NotifyCanExecuteChanged();
    }
    private void RetireSteamCooperative()
    {
        if(_steamContext is null && _steamStage==SteamStage.None) return;
        var reminder = _steamChangeWasConfirmed ? (_steamRateLimit ? CooperativeRestoreKind.SteamLimit : CooperativeRestoreKind.SteamPause) : CooperativeRestoreKind.None;
        _steamContext?.Review.Retire();_steamContext=null;_steamCandidate=null;_steamStamp=default;_steamApprovedStamp=default;_steamRateLimit=false;_steamPersistenceEndUtc=default;_steamChangeWasConfirmed=false;
        bool changed=RememberCooperativeRestore(reminder);
        PublishSteamState(SteamStage.None,null);
        if(changed)NotifyCooperativeRestore();
    }
    private const string SteamResumeReminder = "После игры, если загрузка ещё на паузе, возобновите её вручную в Steam.";
    private const string SteamLimitReminder = "После проверки при необходимости вручную верните запомненный лимит загрузки Steam.";
    private string SteamRestoreReminder => _steamRateLimit ? SteamLimitReminder : SteamResumeReminder;
    private string SteamComparisonBoundary => _steamRateLimit
        ? "Состояние загрузки в следующем окне не измерялось. Причина в Steam, влияние лимита, конкуренция за один физический диск, задержка сети и прирост FPS не доказаны."
        : "Состояние загрузки в следующем окне не измерялось. Причина в Steam, влияние паузы, конкуренция за один физический диск и прирост FPS не доказаны.";
    private void EndSteamCooperative(string text, bool justConfirmedPause = false)
    {
        if(!SteamContextCurrent()) { RetireSteamCooperative();return; }
        // WaitingWindow is reached only after the explicit pause attestation. Do
        // not claim Steam is still paused, or restore a foreign/expired context.
        bool remind = justConfirmedPause || _steamStage is SteamStage.WaitingWindow or SteamStage.AwaitingPersistence;
        _steamContext?.Review.Retire();_steamCandidate=null;_steamPersistenceEndUtc=default;
        PublishSteamState(SteamStage.Comparison,remind ? text + " " + SteamRestoreReminder : text);
    }
    private void RefreshSteamCooperativeContext()
    {
        if(_steamContext is null) return;
        if(!SteamContextCurrent()) { RetireSteamCooperative();return; }
        // Cheap expiry on existing passive progress/loop callbacks only. No
        // 60-slot evidence revalidation here and no timer/provider is created.
        if(_steamStage==SteamStage.Offer && !CanConfirmSteamDownloading) RetireSteamCooperative();
        else if((_steamStage==SteamStage.AwaitingPause && !CanConfirmSteamPaused) ||
            (_steamStage==SteamStage.AwaitingLimit && !CanConfirmSteamLimited))
            EndSteamCooperative("Подтверждение Steam истекло. Opti ничего не менял.");
        else if(_steamStage==SteamStage.WaitingWindow && (!SteamWithin(_steamStamp,TimeSpan.FromMinutes(15),out _) ||
            !SteamWithin(_steamApprovedStamp,TimeSpan.FromMinutes(15),out _)))
            EndSteamCooperative("Сравнение Steam не подтверждено: срок наблюдения истёк. Неизвестное не означает нулевую задержку.");
        else if(_steamStage==SteamStage.AwaitingPersistence)
        {
            var context=_steamContext;
            if(!CanConfirmSteamPersistence && ReferenceEquals(_steamContext,context) && SteamContextCurrent() &&
                _steamStage==SteamStage.AwaitingPersistence)
                EndSteamCooperative("Сравнение Steam не подтверждено: срок подтверждения условий истёк.");
        }
    }

    // The existing already-validated startup acceptance path is the only production caller.
    // The live lifetime/session/source guard applies equally to any internal test invocation.
    internal void AcceptSteamCooperativeWindow(IMonitoringService service,TuneSession? windowOwner,MonitoringResult result)
    {
        RefreshSteamCooperativeContext();
        if(_shutdown || !StartupObservationEnabled || _startupLifetime is not { IsCancellationRequested:false } lifetime ||
            _startupHolds!=0 || _active is not null || IsTrialActive || !main.CanBeginMonitoring() ||
            !ReferenceEquals(main.Session,windowOwner) || !ReferenceEquals(main.Services.SystemMonitoring,service)) return;
        if(_steamContext is null)
        {
            if (HasPendingSteamRestore) return; // settle the previous human choice before another Steam review
            var owner=new object();var clock=main.Services.MonitoringClock;
            _steamContext=new(service,clock,windowOwner,lifetime,owner,new SteamCooperativeReview(service,clock,owner));
        }
        if(!SteamContextCurrent() || _steamContext is not { } c) return;
        if(_steamStage==SteamStage.WaitingWindow)
        {
            // Wrapper rejects a window begun before the actual pause-confirmation;
            // null means wait for the next existing window, never start another one.
            var comparison=c.Review.ObserveNext(c.Owner,result);
            if(!ReferenceEquals(_steamContext,c) || !SteamContextCurrent() || _steamStage!=SteamStage.WaitingWindow) return;
            if(comparison is null) return;
            if(comparison.Outcome != SteamCooperativeOutcome.AwaitingPersistence)
            { EndSteamCooperative("Сравнение Steam не подтверждено: сопоставимых показаний недостаточно. Неизвестное не означает нулевую задержку.");return; }
            // No aggregate metrics leave the workflow before this human attestation.
            bool stamped=TrySteamStamp(c.Clock,out var observed);
            if(!ReferenceEquals(_steamContext,c) || !SteamContextCurrent() || _steamStage!=SteamStage.WaitingWindow) return;
            if(!stamped || observed.Utc<result.EndedUtc || observed.Utc-result.EndedUtc>TimeSpan.FromMinutes(2))
            { EndSteamCooperative("Сравнение Steam не подтверждено: время проверки неизвестно.");return; }
            _steamStamp=observed;_steamPersistenceEndUtc=result.EndedUtc;
            string ask=_steamRateLimit ? "Та же загрузка весь период получала данные по сети с тем же сниженным лимитом?" : "Та же незавершённая загрузка весь период оставалась на ручной паузе?";
            PublishSteamState(SteamStage.AwaitingPersistence,$"{result.StartedUtc.ToLocalTime():HH:mm}–{result.EndedUtc.ToLocalTime():HH:mm} · {ask} Игра и нужные программы работали без изменения сценария? "+SteamRestoreReminder);
            return;
        }
        if(_steamStage is not (SteamStage.None or SteamStage.Offer)) return;
        var preview=c.Review.PreviewDirection(c.Owner,result);
        bool stampedPreview=TrySteamStamp(c.Clock,out var previewStamp);
        if(!ReferenceEquals(_steamContext,c) || !SteamContextCurrent() || _steamStage is not (SteamStage.None or SteamStage.Offer))return;
        if(preview is not { } direction || !stampedPreview)
        { _steamCandidate=null;PublishSteamState(SteamStage.None,null);return; }
        _steamCandidate=result;_steamStamp=previewStamp;
        string pressure = direction==SteamLatencyDirection.Write
            ? "повышенная задержка активной записи" : "повышенная задержка активного чтения";
        PublishSteamState(SteamStage.Offer,$"{result.EndedUtc.ToLocalTime():HH:mm} · {pressure}. Если в этом окне Steam скачивал, а игра и нужные программы работали, можно сравнить наблюдения.");
    }

    [RelayCommand(CanExecute=nameof(CanConfirmSteamDownloading))]
    private void ConfirmSteamDownloading() => ConfirmSteamDownloadingCore(false);

    [RelayCommand(CanExecute=nameof(CanConfirmSteamDownloading))]
    private void ConfirmSteamNetworkDownloading() => ConfirmSteamDownloadingCore(true);

    private void ConfirmSteamDownloadingCore(bool limit)
    {
        if(!CanConfirmSteamDownloading || _steamContext is not { } c || _steamCandidate is not { } result)
        { RefreshSteamCooperativeContext();return; }
        // Explicit attestation and request to open the fixed help page. Workflow
        // revalidates the exact live result and single-use approval at click.
        var guide=limit ? c.Review.ConfirmNetworkDownloadingAndApproveLimit(c.Owner,result) : c.Review.ConfirmDownloadingAndApprove(c.Owner,result);
        var expectedUrl = limit ? "https://help.steampowered.com/en/faqs/view/163C-7C89-406E-2F63" : "https://help.steampowered.com/en/faqs/view/71AB-698D-57EB-178C";
        bool stamped=TrySteamStamp(c.Clock,out var guideStamp);
        if(!ReferenceEquals(_steamContext,c) || _steamStage!=SteamStage.Offer)return;
        if(guide is null || !SteamContextCurrent() || !stamped || guide.OfficialSupport.AbsoluteUri!=expectedUrl)
        { RetireSteamCooperative();return; }
        _steamCandidate=null;_steamStamp=guideStamp;_steamApprovedStamp=guideStamp;
        _steamRateLimit=limit;
        var awaiting = limit ? SteamStage.AwaitingLimit : SteamStage.AwaitingPause;
        PublishSteamState(awaiting,guide.Instructions);
        // Synchronous PropertyChanged/CanExecute observers can change the owner or
        // dismiss this card. Revalidate exact context immediately before opening.
        if(!ReferenceEquals(_steamContext,c) || !SteamContextCurrent() || _steamStage!=awaiting)
        { if(ReferenceEquals(_steamContext,c) && !SteamContextCurrent()) RetireSteamCooperative();return; }
        try { main.Services.OpenPath(guide.OfficialSupport.AbsoluteUri); }
        catch(Exception)
        {
            if(ReferenceEquals(_steamContext,c) && SteamContextCurrent() && _steamStage==awaiting)
                EndSteamCooperative("Не удалось передать запрос открытия инструкции Steam. Opti ничего не менял.");
        }
    }
    [RelayCommand(CanExecute=nameof(CanConfirmSteamPaused))]
    private void ConfirmSteamPaused() => ConfirmSteamChange(false);

    [RelayCommand(CanExecute=nameof(CanConfirmSteamLimited))]
    private void ConfirmSteamLimited() => ConfirmSteamChange(true);

    private void ConfirmSteamChange(bool limit)
    {
        if(!(limit ? CanConfirmSteamLimited : CanConfirmSteamPaused) || _steamRateLimit!=limit || _steamContext is not { } c) { RefreshSteamCooperativeContext();return; }
        var awaiting = limit ? SteamStage.AwaitingLimit : SteamStage.AwaitingPause;
        bool confirmed=limit
            ? c.Review.ConfirmRateLimited(c.Owner,SteamCooperativeLimitObservation.ManualLowerLimitOfSameContinuingNetworkDownload,userConfirmedSameWorkloadAndProtectedApps:true)
            : c.Review.ConfirmPaused(c.Owner,SteamCooperativePauseObservation.ManualPauseOfSameUnfinishedDownload,userConfirmedSameWorkloadAndProtectedApps:true);
        // Keep the new stamp local until the exact owner and awaiting state survive the reads.
        if(!ReferenceEquals(_steamContext,c) || _steamStage!=awaiting) return;
        if(!SteamContextCurrent()) { RetireSteamCooperative();return; }
        if(!confirmed)
        { EndSteamCooperative(limit ? "Изменение лимита Steam не подтверждено. Opti ничего не менял." : "Пауза Steam не подтверждена. Opti ничего не менял.");return; }
        _steamChangeWasConfirmed=true; // snapshot the human attestation before further reentrant clock reads
        bool stamped=TrySteamStamp(c.Clock,out var pauseStamp);
        if(!ReferenceEquals(_steamContext,c) || _steamStage!=awaiting) return;
        if(!SteamContextCurrent()) { RetireSteamCooperative();return; }
        if(!stamped)
        { EndSteamCooperative("Время наблюдения не подтверждено. Opti ничего не менял.",justConfirmedPause:true);return; }
        _steamStamp=pauseStamp;
        string confirmedText = limit
            ? "По вашей отметке, та же незавершённая загрузка продолжает получать данные по сети с вручную сниженным лимитом, игра и нужные программы продолжаются. "
            : "По вашей отметке, вы вручную приостановили ту же незавершённую загрузку, игра и нужные программы продолжаются. ";
        PublishSteamState(SteamStage.WaitingWindow,confirmedText + "Opti сравнит следующее подходящее фоновое окно; дополнительная проверка не запускается. " + SteamRestoreReminder);
    }
    [RelayCommand(CanExecute=nameof(CanConfirmSteamPersistence))]
    private void ConfirmSteamPersistence() => ConfirmSteamPersistenceCore(true);

    [RelayCommand(CanExecute=nameof(CanConfirmSteamPersistence))]
    private void DeclineSteamPersistence() => ConfirmSteamPersistenceCore(false);

    private void ConfirmSteamPersistenceCore(bool confirmed)
    {
        var c=_steamContext;
        if(c is null || !CanConfirmSteamPersistence || !ReferenceEquals(_steamContext,c) || !SteamContextCurrent() || _steamStage!=SteamStage.AwaitingPersistence)
        { if(ReferenceEquals(_steamContext,c))RefreshSteamCooperativeContext();return; }
        var expected=confirmed ? (_steamRateLimit ? SteamCooperativePersistenceObservation.SameContinuingNetworkDownloadStayedAtLowerLimit
            : SteamCooperativePersistenceObservation.SameUnfinishedDownloadStayedManuallyPaused) : SteamCooperativePersistenceObservation.Unknown;
        var comparison=c.Review.ConfirmPersistence(c.Owner,expected,confirmed);
        if(!ReferenceEquals(_steamContext,c) || !SteamContextCurrent() || _steamStage!=SteamStage.AwaitingPersistence)return;
        if(comparison is null || comparison.Outcome is SteamCooperativeOutcome.Unconfirmed or SteamCooperativeOutcome.AwaitingPersistence)
        { EndSteamCooperative("Сравнение Steam не подтверждено: условия всего окна не подтверждены.");return; }
        if(comparison.Activity is { IsQualified:true } activity &&
            (comparison.Outcome,comparison.Direction) is (SteamCooperativeOutcome.ReadActivityOnly,SteamLatencyDirection.Read) or
                (SteamCooperativeOutcome.WriteActivityOnly,SteamLatencyDirection.Write))
        {
            string operation = comparison.Direction==SteamLatencyDirection.Write ? "записи" : "чтения";
            EndSteamCooperative($"По вашей отметке, условия сохранялись. Активность {operation} по ПК: {activity.Before.ActivePolls}/{activity.Before.KnownPolls} → {activity.After.ActivePolls}/{activity.After.KnownPolls} опросов с известной активностью. В следующем окне задержка измерена в {activity.After.LatencyMeasuredPolls} активных опросах — недостаточно для сравнения задержек (простой не равен 0 мс). {SteamComparisonBoundary}");
            return;
        }
        if(comparison.BeforeMeasured is not int bm || comparison.BeforeElevated is not int be || comparison.AfterMeasured is not int am || comparison.AfterElevated is not int ae ||
            comparison.Direction is not (SteamLatencyDirection.Read or SteamLatencyDirection.Write))
        { EndSteamCooperative("Сравнение Steam не подтверждено: сопоставимых показаний недостаточно. Неизвестное не означает нулевую задержку.");return; }
        string conclusion=comparison.Outcome switch
        {
            SteamCooperativeOutcome.FewerElevatedReadPolls or SteamCooperativeOutcome.FewerElevatedWritePolls=>"В следующем окне доля таких опросов меньше.",
            SteamCooperativeOutcome.MoreElevatedReadPolls or SteamCooperativeOutcome.MoreElevatedWritePolls=>"В следующем окне доля таких опросов больше.",
            _=>"В следующем окне выраженного изменения доли нет.",
        };
        string metricText = comparison.Direction==SteamLatencyDirection.Write
            ? "Повышенная задержка активной записи по ПК" : "Повышенная задержка активного чтения по ПК";
        EndSteamCooperative($"По вашей отметке, условия сохранялись. {metricText}: {be}/{bm} → {ae}/{am} опросов. {conclusion} {SteamComparisonBoundary}");
    }

    [RelayCommand]
    private void DismissSteamCooperative()
    {
        if(!HasSteamCooperativeCard) { RefreshSteamCooperativeContext();return; }
        var context = _steamContext;
        bool remind = _steamStage is SteamStage.WaitingWindow or SteamStage.AwaitingPersistence;
        _steamContext?.Review.Retire();_steamCandidate=null;_steamPersistenceEndUtc=default;
        var reminder = _steamChangeWasConfirmed ? (_steamRateLimit ? CooperativeRestoreKind.SteamLimit : CooperativeRestoreKind.SteamPause) : CooperativeRestoreKind.None;
        _steamChangeWasConfirmed=false;
        bool changed=RememberCooperativeRestore(reminder);
        PublishSteamState(SteamStage.Dismissed,null);
        if(changed)NotifyCooperativeRestore();
        // One transient message only for explicit dismissal of a confirmed pause.
        // Do not resurrect the card or disclose an old owner's state after reentrant navigation.
        if(remind && ReferenceEquals(_steamContext,context) && SteamContextCurrent() && _steamStage==SteamStage.Dismissed)
            main.ShowMessage(SteamRestoreReminder);
    }
}
