using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

public sealed partial class QuickMonitorViewModel
{
    // UI-dispatcher-owned optional cooperative review. No Steam client API, process
    // mutation, network probe, setting write, extra timer or monitoring request.
    private enum SteamStage { None, Offer, AwaitingPause, WaitingWindow, Comparison, Dismissed }
    private sealed record SteamContext(IMonitoringService Service, TimeProvider Clock, TuneSession? Session,
        CancellationTokenSource Lifetime, object Owner, SteamCooperativeReview Review);
    private readonly record struct SteamStamp(long Tick, long Frequency, DateTimeOffset Utc);
    private SteamContext? _steamContext;
    private SteamStage _steamStage;
    private MonitoringResult? _steamCandidate;
    private SteamStamp _steamStamp, _steamApprovedStamp;
    [ObservableProperty] private string? _steamCooperativeText;
    public bool HasSteamCooperativeCard => SteamContextCurrent() && _steamStage is not (SteamStage.None or SteamStage.Dismissed);
    public bool CanConfirmSteamDownloading => SteamContextCurrent() && _steamStage == SteamStage.Offer && _steamCandidate is not null &&
        SteamWithin(_steamStamp,TimeSpan.FromMinutes(2), out var now) && now.Utc >= _steamCandidate.EndedUtc && now.Utc-_steamCandidate.EndedUtc<=TimeSpan.FromMinutes(2);
    public bool CanConfirmSteamPaused => SteamContextCurrent() && _steamStage == SteamStage.AwaitingPause && SteamWithin(_steamStamp,TimeSpan.FromMinutes(2),out _);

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
        ConfirmSteamDownloadingCommand.NotifyCanExecuteChanged(); ConfirmSteamPausedCommand.NotifyCanExecuteChanged();
    }
    private void RetireSteamCooperative()
    {
        if(_steamContext is null && _steamStage==SteamStage.None) return;
        _steamContext?.Review.Retire();_steamContext=null;_steamCandidate=null;_steamStamp=default;_steamApprovedStamp=default;
        PublishSteamState(SteamStage.None,null);
    }
    private const string SteamResumeReminder = "После игры, если загрузка ещё на паузе, возобновите её вручную в Steam.";
    private void EndSteamCooperative(string text, bool justConfirmedPause = false)
    {
        if(!SteamContextCurrent()) { RetireSteamCooperative();return; }
        // WaitingWindow is reached only after the explicit pause attestation. Do
        // not claim Steam is still paused, or restore a foreign/expired context.
        bool remind = justConfirmedPause || _steamStage == SteamStage.WaitingWindow;
        _steamContext?.Review.Retire();_steamCandidate=null;
        PublishSteamState(SteamStage.Comparison,remind ? text + " " + SteamResumeReminder : text);
    }
    private void RefreshSteamCooperativeContext()
    {
        if(_steamContext is null) return;
        if(!SteamContextCurrent()) { RetireSteamCooperative();return; }
        // Cheap expiry on existing passive progress/loop callbacks only. No
        // 60-slot evidence revalidation here and no timer/provider is created.
        if(_steamStage==SteamStage.Offer && !CanConfirmSteamDownloading) RetireSteamCooperative();
        else if(_steamStage==SteamStage.AwaitingPause && !CanConfirmSteamPaused)
            EndSteamCooperative("Подтверждение Steam истекло. Opti ничего не менял.");
        else if(_steamStage==SteamStage.WaitingWindow && (!SteamWithin(_steamStamp,TimeSpan.FromMinutes(15),out _) ||
            !SteamWithin(_steamApprovedStamp,TimeSpan.FromMinutes(15),out _)))
            EndSteamCooperative("Сравнение Steam не подтверждено: срок наблюдения истёк. Неизвестное не означает нулевую задержку.");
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
            var owner=new object();var clock=main.Services.MonitoringClock;
            _steamContext=new(service,clock,windowOwner,lifetime,owner,new SteamCooperativeReview(service,clock,owner));
        }
        if(!SteamContextCurrent() || _steamContext is not { } c) return;
        if(_steamStage==SteamStage.WaitingWindow)
        {
            // Wrapper rejects a window begun before the actual pause-confirmation;
            // null means wait for the next existing window, never start another one.
            var comparison=c.Review.ObserveNext(c.Owner,result);
            if(comparison is null) return;
            if(comparison.Outcome==SteamCooperativeOutcome.Unconfirmed || comparison.BeforeMeasured is not int bm ||
                comparison.BeforeElevated is not int be || comparison.AfterMeasured is not int am || comparison.AfterElevated is not int ae ||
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
            EndSteamCooperative($"{metricText}: {be}/{bm} → {ae}/{am} опросов. {conclusion} Причина в Steam, влияние паузы, конкуренция за один физический диск и прирост FPS не доказаны.");
            return;
        }
        if(_steamStage is not (SteamStage.None or SteamStage.Offer)) return;
        if(c.Review.PreviewDirection(c.Owner,result) is not { } direction || !TrySteamStamp(c.Clock,out _steamStamp))
        { _steamCandidate=null;PublishSteamState(SteamStage.None,null);return; }
        _steamCandidate=result;
        string pressure = direction==SteamLatencyDirection.Write
            ? "повышенная задержка активной записи" : "повышенная задержка активного чтения";
        PublishSteamState(SteamStage.Offer,$"{result.EndedUtc.ToLocalTime():HH:mm} · {pressure}. Если в этом окне Steam скачивал, а игра и нужные программы работали, можно сравнить наблюдения.");
    }

    [RelayCommand(CanExecute=nameof(CanConfirmSteamDownloading))]
    private void ConfirmSteamDownloading()
    {
        if(!CanConfirmSteamDownloading || _steamContext is not { } c || _steamCandidate is not { } result)
        { RefreshSteamCooperativeContext();return; }
        // Explicit attestation and request to open the fixed help page. Workflow
        // revalidates the exact live result and single-use approval at click.
        var guide=c.Review.ConfirmDownloadingAndApprove(c.Owner,result);
        _steamCandidate=null;
        if(guide is null || !SteamContextCurrent() || !TrySteamStamp(c.Clock,out _steamStamp) ||
            guide.OfficialSupport.AbsoluteUri!="https://help.steampowered.com/en/faqs/view/71AB-698D-57EB-178C")
        { RetireSteamCooperative();return; }
        _steamApprovedStamp=_steamStamp;
        PublishSteamState(SteamStage.AwaitingPause,guide.Instructions);
        // Synchronous PropertyChanged/CanExecute observers can change the owner or
        // dismiss this card. Revalidate exact context immediately before opening.
        if(!ReferenceEquals(_steamContext,c) || !SteamContextCurrent() || _steamStage!=SteamStage.AwaitingPause)
        { if(ReferenceEquals(_steamContext,c) && !SteamContextCurrent()) RetireSteamCooperative();return; }
        try { main.Services.OpenPath(guide.OfficialSupport.AbsoluteUri); }
        catch(Exception)
        {
            if(ReferenceEquals(_steamContext,c) && SteamContextCurrent() && _steamStage==SteamStage.AwaitingPause)
                EndSteamCooperative("Не удалось передать запрос открытия инструкции Steam. Opti ничего не менял.");
        }
    }
    [RelayCommand(CanExecute=nameof(CanConfirmSteamPaused))]
    private void ConfirmSteamPaused()
    {
        if(!CanConfirmSteamPaused || _steamContext is not { } c) { RefreshSteamCooperativeContext();return; }
        bool confirmed=c.Review.ConfirmPaused(c.Owner,SteamCooperativePauseObservation.ManualPauseOfSameUnfinishedDownload,userConfirmedSameWorkloadAndProtectedApps:true);
        // Keep the new stamp local until the exact owner and awaiting state survive the reads.
        if(!ReferenceEquals(_steamContext,c) || _steamStage!=SteamStage.AwaitingPause) return;
        if(!SteamContextCurrent()) { RetireSteamCooperative();return; }
        if(!confirmed)
        { EndSteamCooperative("Пауза Steam не подтверждена. Opti ничего не менял.");return; }
        bool stamped=TrySteamStamp(c.Clock,out var pauseStamp);
        if(!ReferenceEquals(_steamContext,c) || _steamStage!=SteamStage.AwaitingPause) return;
        if(!SteamContextCurrent()) { RetireSteamCooperative();return; }
        if(!stamped)
        { EndSteamCooperative("Время наблюдения не подтверждено. Opti ничего не менял.",justConfirmedPause:true);return; }
        _steamStamp=pauseStamp;
        PublishSteamState(SteamStage.WaitingWindow,"По вашей отметке, вы вручную приостановили ту же незавершённую загрузку, игра и нужные программы продолжаются. Opti сравнит следующее подходящее фоновое окно; дополнительная проверка не запускается. " + SteamResumeReminder);
    }
    [RelayCommand]
    private void DismissSteamCooperative()
    {
        if(!HasSteamCooperativeCard) { RefreshSteamCooperativeContext();return; }
        var context = _steamContext;
        bool remind = _steamStage == SteamStage.WaitingWindow;
        _steamContext?.Review.Retire();_steamCandidate=null;PublishSteamState(SteamStage.Dismissed,null);
        // One transient message only for explicit dismissal of a confirmed pause.
        // Do not resurrect the card or disclose an old owner's state after reentrant navigation.
        if(remind && ReferenceEquals(_steamContext,context) && SteamContextCurrent() && _steamStage==SteamStage.Dismissed)
            main.ShowMessage(SteamResumeReminder);
    }
}
